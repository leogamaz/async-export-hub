using System.Text.Json.Serialization;
using ExportHub.Api.Data;
using ExportHub.Api.Options;
using ExportHub.Api.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection(DatabaseOptions.SectionName));
builder.Services.Configure<RabbitMqOptions>(builder.Configuration.GetSection(RabbitMqOptions.SectionName));
builder.Services.Configure<ExportStorageOptions>(builder.Configuration.GetSection(ExportStorageOptions.SectionName));

builder.Services.AddSingleton<DatabaseInitializer>();
builder.Services.AddSingleton<ExportJobRepository>();
builder.Services.AddHostedService<OutboxRelayService>();

builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    });

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

builder.Services.AddCors(options =>
{
    options.AddPolicy("LocalDev", policy =>
    {
        policy.WithOrigins("http://localhost:4200")
            .AllowAnyHeader()
            .AllowAnyMethod();
    });
});

var app = builder.Build();

// Ensure storage directory exists
var storageRoot = app.Configuration[$"{ExportStorageOptions.SectionName}:RootPath"] ?? "./exports_data";
Directory.CreateDirectory(storageRoot);

// Initialize PostgreSQL schema and seed synthetic orders with retry on startup
var initializer = app.Services.GetRequiredService<DatabaseInitializer>();
var logger = app.Services.GetRequiredService<ILogger<Program>>();
for (var attempt = 1; attempt <= 10; attempt++)
{
    try
    {
        await initializer.InitializeAsync();
        break;
    }
    catch (Exception ex) when (attempt < 10)
    {
        logger.LogWarning(ex, "Database initialization attempt {Attempt}/10 failed; retrying in 2s...", attempt);
        await Task.Delay(TimeSpan.FromSeconds(2));
    }
}

var enableSwagger = app.Environment.IsDevelopment() ||
    builder.Configuration.GetValue<bool>("EnableSwagger");
if (enableSwagger)
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseCors("LocalDev");
app.MapControllers();

app.MapGet("/health", async (ExportJobRepository repo, CancellationToken ct) =>
{
    try
    {
        var ok = await repo.CheckHealthAsync(ct);
        return ok ? Results.Ok(new { status = "healthy" }) : Results.StatusCode(503);
    }
    catch (Exception ex)
    {
        return Results.Json(new { status = "unhealthy", error = ex.Message }, statusCode: 503);
    }
});

app.Run();
