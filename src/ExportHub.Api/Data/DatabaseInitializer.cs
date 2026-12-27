using Dapper;
using ExportHub.Api.Options;
using ExportHub.Contracts;
using Microsoft.Extensions.Options;
using Npgsql;

namespace ExportHub.Api.Data;

public sealed class DatabaseInitializer(
    IOptions<DatabaseOptions> options,
    ILogger<DatabaseInitializer> logger)
{
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var cs = options.Value.ConnectionString;
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync(cancellationToken);

        const string schemaSql = """
            CREATE TABLE IF NOT EXISTS orders (
                id BIGSERIAL PRIMARY KEY,
                order_number VARCHAR(32) NOT NULL UNIQUE,
                customer_name VARCHAR(120) NOT NULL,
                customer_email VARCHAR(160) NOT NULL,
                status VARCHAR(24) NOT NULL,
                region VARCHAR(32) NOT NULL,
                total_amount NUMERIC(12,2) NOT NULL,
                created_at TIMESTAMPTZ NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_orders_filter
                ON orders (created_at, status, region);

            CREATE TABLE IF NOT EXISTS export_jobs (
                id UUID PRIMARY KEY,
                idempotency_key VARCHAR(128) NULL UNIQUE,
                format VARCHAR(16) NOT NULL,
                filters_json JSONB NOT NULL,
                status VARCHAR(24) NOT NULL,
                total_rows INT NOT NULL DEFAULT 0,
                processed_rows INT NOT NULL DEFAULT 0,
                attempt_count INT NOT NULL DEFAULT 0,
                max_attempts INT NOT NULL DEFAULT 3,
                lease_owner VARCHAR(128) NULL,
                lease_expires_at TIMESTAMPTZ NULL,
                file_path TEXT NULL,
                error_message TEXT NULL,
                created_at TIMESTAMPTZ NOT NULL,
                started_at TIMESTAMPTZ NULL,
                completed_at TIMESTAMPTZ NULL
            );

            CREATE INDEX IF NOT EXISTS ix_export_jobs_created_at
                ON export_jobs (created_at DESC);

            CREATE TABLE IF NOT EXISTS outbox_messages (
                id UUID PRIMARY KEY,
                job_id UUID NOT NULL REFERENCES export_jobs(id) ON DELETE CASCADE,
                payload_json JSONB NOT NULL,
                published_at TIMESTAMPTZ NULL,
                attempt_count INT NOT NULL DEFAULT 0,
                last_error TEXT NULL,
                created_at TIMESTAMPTZ NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_outbox_pending
                ON outbox_messages (published_at, created_at);
            """;

        await conn.ExecuteAsync(new CommandDefinition(schemaSql, cancellationToken: cancellationToken));

        var existingCount = await conn.ExecuteScalarAsync<long>(
            new CommandDefinition("SELECT COUNT(*) FROM orders;", cancellationToken: cancellationToken));

        if (existingCount > 0)
        {
            logger.LogInformation("Orders table already contains {Count} rows; skipping seed.", existingCount);
            return;
        }

        var seedCount = Math.Max(0, options.Value.SeedOrderCount);
        if (seedCount == 0) return;

        logger.LogInformation("Seeding {Count} synthetic e-commerce orders...", seedCount);

        string[] firstNames = ["Alex", "Jordan", "Taylor", "Morgan", "Casey", "Riley", "Sam", "Jamie", "Avery", "Quinn", "Lucas", "Mariana", "Bruno", "Camila", "Diego", "Fernanda"];
        string[] lastNames = ["Smith", "Johnson", "Williams", "Brown", "Jones", "Garcia", "Miller", "Davis", "Silva", "Santos", "Oliveira", "Souza", "Costa", "Pereira"];
        var statuses = Enum.GetNames<OrderStatus>();
        var regions = Enum.GetNames<OrderRegion>();
        var rng = new Random(42);
        var now = DateTimeOffset.UtcNow;

        await using var writer = await conn.BeginBinaryImportAsync(
            "COPY orders (order_number, customer_name, customer_email, status, region, total_amount, created_at) FROM STDIN (FORMAT BINARY)",
            cancellationToken);

        for (var i = 1; i <= seedCount; i++)
        {
            var first = firstNames[rng.Next(firstNames.Length)];
            var last = lastNames[rng.Next(lastNames.Length)];
            var fullName = $"{first} {last}";
            var email = $"{first.ToLowerInvariant()}.{last.ToLowerInvariant()}.{i}@example.com";
            var status = statuses[rng.Next(statuses.Length)];
            var region = regions[rng.Next(regions.Length)];
            var amount = Math.Round((decimal)(rng.NextDouble() * 1450 + 19.90), 2);
            var createdAt = now.AddDays(-rng.Next(0, 365)).AddMinutes(-rng.Next(0, 1440));

            await writer.StartRowAsync(cancellationToken);
            await writer.WriteAsync($"ORD-{i:D6}", NpgsqlTypes.NpgsqlDbType.Varchar, cancellationToken);
            await writer.WriteAsync(fullName, NpgsqlTypes.NpgsqlDbType.Varchar, cancellationToken);
            await writer.WriteAsync(email, NpgsqlTypes.NpgsqlDbType.Varchar, cancellationToken);
            await writer.WriteAsync(status, NpgsqlTypes.NpgsqlDbType.Varchar, cancellationToken);
            await writer.WriteAsync(region, NpgsqlTypes.NpgsqlDbType.Varchar, cancellationToken);
            await writer.WriteAsync(amount, NpgsqlTypes.NpgsqlDbType.Numeric, cancellationToken);
            await writer.WriteAsync(createdAt.UtcDateTime, NpgsqlTypes.NpgsqlDbType.TimestampTz, cancellationToken);
        }

        await writer.CompleteAsync(cancellationToken);
        logger.LogInformation("Seeded {Count} synthetic e-commerce orders.", seedCount);
    }
}
