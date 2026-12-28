using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ExportHub.Api.Controllers;
using ExportHub.Contracts;
using ExportHub.Worker.Data;
using ExportHub.Worker.Options;
using ExportHub.Worker.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using RabbitMQ.Client;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace ExportHub.IntegrationTests;

[CollectionDefinition(Name)]
public sealed class ExportHubCollection : ICollectionFixture<ExportHubFixture>
{
    public const string Name = "export-hub";
}

/// <summary>
/// Hosts the real API (with its outbox relay) against disposable PostgreSQL and RabbitMQ containers.
/// Workers are started by each test, so a test controls when messages are consumed.
/// </summary>
public sealed class ExportHubFixture : IAsyncLifetime
{
    private const string DatabaseName = "exporthub";
    private const string RabbitUser = "exporthub";
    private const string RabbitPassword = "exporthub_test";

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine")
        .WithDatabase(DatabaseName)
        .Build();

    private readonly RabbitMqContainer _rabbit = new RabbitMqBuilder("rabbitmq:3-management-alpine")
        .WithUsername(RabbitUser)
        .WithPassword(RabbitPassword)
        .Build();

    private WebApplicationFactory<ExportsController>? _api;

    public string StoragePath { get; } =
        Path.Combine(Path.GetTempPath(), $"exporthub-it-{Guid.NewGuid():N}");

    public HttpClient Client { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _rabbit.StartAsync());

        _api = new WebApplicationFactory<ExportsController>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Database:ConnectionString", _postgres.GetConnectionString());
            builder.UseSetting("RabbitMq:Host", _rabbit.Hostname);
            builder.UseSetting("RabbitMq:Port", _rabbit.GetMappedPublicPort(5672).ToString());
            builder.UseSetting("RabbitMq:Username", RabbitUser);
            builder.UseSetting("RabbitMq:Password", RabbitPassword);
            builder.UseSetting("ExportStorage:RootPath", StoragePath);
        });
        Client = _api.CreateClient();
    }

    public async Task DisposeAsync()
    {
        if (_api is not null) await _api.DisposeAsync();
        await _postgres.DisposeAsync();
        await _rabbit.DisposeAsync();
        if (Directory.Exists(StoragePath)) Directory.Delete(StoragePath, recursive: true);
    }

    public WorkerJobRepository CreateWorkerRepository() =>
        new(MsOptions.Create(new DatabaseOptions { ConnectionString = _postgres.GetConnectionString() }));

    public async Task<RunningWorker> StartWorkerAsync()
    {
        var service = new ExportConsumerService(
            CreateWorkerRepository(),
            MsOptions.Create(new RabbitMqOptions
            {
                Host = _rabbit.Hostname,
                Port = _rabbit.GetMappedPublicPort(5672),
                Username = RabbitUser,
                Password = RabbitPassword
            }),
            MsOptions.Create(new WorkerOptions { StorageRootPath = StoragePath }),
            NullLogger<ExportConsumerService>.Instance);

        await service.StartAsync(CancellationToken.None);
        return new RunningWorker(service);
    }

    public async Task<Guid> QueueExportAsync(ExportFormat format)
    {
        var response = await Client.PostAsJsonAsync("/api/v1/exports", new { format = format.ToString() });
        response.EnsureSuccessStatusCode();
        var job = await response.Content.ReadFromJsonAsync<JsonNode>();
        return job!["id"]!.GetValue<Guid>();
    }

    /// <summary>Returns the job, or null while the API cannot reach the database.</summary>
    public async Task<JobSnapshot?> GetJobAsync(Guid id)
    {
        using var response = await Client.GetAsync($"/api/v1/exports/{id}");
        if (!response.IsSuccessStatusCode) return null;

        var job = await response.Content.ReadFromJsonAsync<JsonNode>();
        return new JobSnapshot(
            job!["status"]!.GetValue<string>(),
            job["processedRows"]!.GetValue<int>(),
            job["attemptCount"]!.GetValue<int>());
    }

    public async Task<JobSnapshot?> WaitForJobAsync(Guid id, Func<JobSnapshot, bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        JobSnapshot? job;
        do
        {
            job = await GetJobAsync(id);
            if (job is not null && condition(job)) return job;
            await Task.Delay(10);
        }
        while (DateTime.UtcNow < deadline);

        return job;
    }

    /// <summary>Waits until the queue holds exactly this many messages that no worker has taken.</summary>
    public async Task WaitForReadyMessagesAsync(
        uint expected,
        TimeSpan timeout,
        string queue = RabbitMqConstants.MainQueue)
    {
        var factory = new ConnectionFactory { Uri = new Uri(_rabbit.GetConnectionString()) };
        await using var connection = await factory.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();

        var deadline = DateTime.UtcNow + timeout;
        uint ready;
        do
        {
            ready = await channel.MessageCountAsync(queue);
            if (ready == expected) return;
            await Task.Delay(50);
        }
        while (DateTime.UtcNow < deadline);

        Assert.Fail($"Expected {expected} ready message(s) in {queue}, found {ready}.");
    }

    /// <summary>Simulates an outage: drops open connections and refuses new ones, or accepts them again.</summary>
    public async Task SetDatabaseAvailableAsync(bool available)
    {
        var admin = new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString()) { Database = "postgres" };
        await using var conn = new NpgsqlConnection(admin.ConnectionString);
        await conn.OpenAsync();

        await using (var alter = new NpgsqlCommand(
            $"ALTER DATABASE {DatabaseName} WITH ALLOW_CONNECTIONS {(available ? "true" : "false")};", conn))
        {
            await alter.ExecuteNonQueryAsync();
        }

        if (available) return;

        await using var terminate = new NpgsqlCommand(
            $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{DatabaseName}';", conn);
        await terminate.ExecuteNonQueryAsync();
    }
}

public sealed record JobSnapshot(string Status, int ProcessedRows, int AttemptCount);

public sealed class RunningWorker(ExportConsumerService service) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        await service.StopAsync(CancellationToken.None);
        service.Dispose();
    }
}
