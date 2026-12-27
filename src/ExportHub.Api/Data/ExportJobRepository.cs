using System.Text.Json;
using Dapper;
using ExportHub.Api.Options;
using ExportHub.Contracts;
using Microsoft.Extensions.Options;
using Npgsql;

namespace ExportHub.Api.Data;

public sealed record OutboxRecord(Guid Id, Guid JobId, string PayloadJson, int AttemptCount);

public sealed class ExportJobRepository(IOptions<DatabaseOptions> options)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private NpgsqlConnection CreateConnection() => new(options.Value.ConnectionString);

    private async Task<ExportJobResponse?> GetByIdempotencyKeyAsync(string key, CancellationToken ct)
    {
        await using var conn = CreateConnection();
        const string sql = """
            SELECT id, format, filters_json, status, total_rows, processed_rows,
                   attempt_count, max_attempts, file_path, error_message,
                   created_at, started_at, completed_at
            FROM export_jobs
            WHERE idempotency_key = @Key;
            """;
        var row = await conn.QuerySingleOrDefaultAsync<ExportJobRow>(new CommandDefinition(sql, new { Key = key }, cancellationToken: ct));
        return row?.ToResponse();
    }

    /// <summary>
    /// Creates the job and its outbox message atomically. When the idempotency key is already taken,
    /// including by a concurrent request, returns the existing job with <c>Created = false</c>.
    /// </summary>
    public async Task<(ExportJobResponse Job, bool Created)> CreateJobWithOutboxAsync(
        CreateExportRequest request,
        string? idempotencyKey,
        CancellationToken ct)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var key = string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey.Trim();
        var jobId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var filters = new ExportFilters(
            request.FromDate,
            request.ToDate,
            request.Status,
            request.Region,
            request.SimulateFailure);
        var filtersJson = JsonSerializer.Serialize(filters, JsonOptions);

        const string insertJobSql = """
            INSERT INTO export_jobs (
                id, idempotency_key, format, filters_json, status,
                total_rows, processed_rows, attempt_count, max_attempts, created_at
            )
            VALUES (
                @Id, @IdempotencyKey, @Format, CAST(@FiltersJson AS jsonb), @Status,
                0, 0, 0, 3, @CreatedAt
            )
            ON CONFLICT (idempotency_key) DO NOTHING;
            """;

        // On a conflict PostgreSQL waits for the competing transaction, so the winner is visible afterwards.
        var inserted = await conn.ExecuteAsync(new CommandDefinition(
            insertJobSql,
            new
            {
                Id = jobId,
                IdempotencyKey = key,
                Format = request.Format.ToString(),
                FiltersJson = filtersJson,
                Status = ExportJobStatus.Pending.ToString(),
                CreatedAt = now
            },
            tx,
            cancellationToken: ct));

        if (inserted == 0)
        {
            await tx.RollbackAsync(ct);
            var existing = await GetByIdempotencyKeyAsync(key!, ct)
                ?? throw new InvalidOperationException("Idempotency key conflict without a matching export job.");
            return (existing, false);
        }

        var message = new ExportRequestedMessage(jobId, now, RetryAttempt: 0);
        var payloadJson = JsonSerializer.Serialize(message, JsonOptions);

        const string insertOutboxSql = """
            INSERT INTO outbox_messages (id, job_id, payload_json, attempt_count, created_at)
            VALUES (@Id, @JobId, CAST(@PayloadJson AS jsonb), 0, @CreatedAt);
            """;

        await conn.ExecuteAsync(new CommandDefinition(
            insertOutboxSql,
            new { Id = Guid.NewGuid(), JobId = jobId, PayloadJson = payloadJson, CreatedAt = now },
            tx,
            cancellationToken: ct));

        await tx.CommitAsync(ct);

        var job = new ExportJobResponse(
            jobId,
            request.Format,
            filters,
            ExportJobStatus.Pending,
            0, 0, 0, 3,
            null, null,
            now, null, null);
        return (job, true);
    }

    public async Task<ExportJobResponse?> GetByIdAsync(Guid id, CancellationToken ct)
    {
        await using var conn = CreateConnection();
        const string sql = """
            SELECT id, format, filters_json, status, total_rows, processed_rows,
                   attempt_count, max_attempts, file_path, error_message,
                   created_at, started_at, completed_at
            FROM export_jobs
            WHERE id = @Id;
            """;
        var row = await conn.QuerySingleOrDefaultAsync<ExportJobRow>(new CommandDefinition(sql, new { Id = id }, cancellationToken: ct));
        return row?.ToResponse();
    }

    public async Task<ExportJobListResponse> ListAsync(int page, int pageSize, CancellationToken ct)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var offset = (page - 1) * pageSize;

        await using var conn = CreateConnection();
        const string itemsSql = """
            SELECT id, format, filters_json, status, total_rows, processed_rows,
                   attempt_count, max_attempts, file_path, error_message,
                   created_at, started_at, completed_at
            FROM export_jobs
            ORDER BY created_at DESC
            LIMIT @PageSize OFFSET @Offset;
            """;

        const string summarySql = """
            SELECT
                COUNT(*)::int AS Total,
                COUNT(*) FILTER (WHERE status IN ('Pending', 'Processing'))::int AS Active,
                COUNT(*) FILTER (WHERE status = 'Completed')::int AS Completed,
                COUNT(*) FILTER (WHERE status = 'Failed')::int AS Failed,
                COUNT(*) FILTER (WHERE status = 'Cancelled')::int AS Cancelled
            FROM export_jobs;
            """;

        var rows = await conn.QueryAsync<ExportJobRow>(new CommandDefinition(itemsSql, new { PageSize = pageSize, Offset = offset }, cancellationToken: ct));
        var summary = await conn.QuerySingleAsync<ExportSummaryResponse>(new CommandDefinition(summarySql, cancellationToken: ct));

        return new ExportJobListResponse(
            rows.Select(r => r.ToResponse()).ToList(),
            summary.Total,
            page,
            pageSize,
            summary);
    }

    public async Task<bool> CancelAsync(Guid id, CancellationToken ct)
    {
        await using var conn = CreateConnection();
        const string sql = """
            UPDATE export_jobs
            SET status = 'Cancelled',
                lease_owner = NULL,
                lease_expires_at = NULL,
                completed_at = COALESCE(completed_at, @Now)
            WHERE id = @Id
              AND status IN ('Pending', 'Processing');
            """;
        var affected = await conn.ExecuteAsync(new CommandDefinition(sql, new { Id = id, Now = DateTimeOffset.UtcNow }, cancellationToken: ct));
        return affected > 0;
    }

    public async Task<bool> RetryJobWithOutboxAsync(Guid id, CancellationToken ct)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var now = DateTimeOffset.UtcNow;
        const string updateSql = """
            UPDATE export_jobs
            SET status = 'Pending',
                processed_rows = 0,
                total_rows = 0,
                attempt_count = 0,
                lease_owner = NULL,
                lease_expires_at = NULL,
                error_message = NULL,
                file_path = NULL,
                started_at = NULL,
                completed_at = NULL
            WHERE id = @Id
              AND status IN ('Failed', 'Cancelled');
            """;

        var affected = await conn.ExecuteAsync(new CommandDefinition(updateSql, new { Id = id }, tx, cancellationToken: ct));
        if (affected == 0)
        {
            await tx.RollbackAsync(ct);
            return false;
        }

        var message = new ExportRequestedMessage(id, now, RetryAttempt: 0);
        var payloadJson = JsonSerializer.Serialize(message, JsonOptions);

        const string insertOutboxSql = """
            INSERT INTO outbox_messages (id, job_id, payload_json, attempt_count, created_at)
            VALUES (@Id, @JobId, CAST(@PayloadJson AS jsonb), 0, @CreatedAt);
            """;
        await conn.ExecuteAsync(new CommandDefinition(
            insertOutboxSql,
            new { Id = Guid.NewGuid(), JobId = id, PayloadJson = payloadJson, CreatedAt = now },
            tx,
            cancellationToken: ct));

        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<OutboxRecord>> GetPendingOutboxBatchAsync(int batchSize, CancellationToken ct)
    {
        await using var conn = CreateConnection();
        const string sql = """
            SELECT id AS Id, job_id AS JobId, payload_json::text AS PayloadJson, attempt_count AS AttemptCount
            FROM outbox_messages
            WHERE published_at IS NULL
            ORDER BY created_at
            LIMIT @BatchSize;
            """;
        var rows = await conn.QueryAsync<OutboxRecord>(new CommandDefinition(sql, new { BatchSize = batchSize }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task MarkOutboxPublishedAsync(Guid id, CancellationToken ct)
    {
        await using var conn = CreateConnection();
        const string sql = """
            UPDATE outbox_messages
            SET published_at = @Now,
                attempt_count = attempt_count + 1,
                last_error = NULL
            WHERE id = @Id;
            """;
        await conn.ExecuteAsync(new CommandDefinition(sql, new { Id = id, Now = DateTimeOffset.UtcNow }, cancellationToken: ct));
    }

    public async Task MarkOutboxFailedAsync(Guid id, string error, CancellationToken ct)
    {
        await using var conn = CreateConnection();
        const string sql = """
            UPDATE outbox_messages
            SET attempt_count = attempt_count + 1,
                last_error = @Error
            WHERE id = @Id;
            """;
        await conn.ExecuteAsync(new CommandDefinition(sql, new { Id = id, Error = error.Length > 500 ? error[..500] : error }, cancellationToken: ct));
    }

    public async Task<bool> CheckHealthAsync(CancellationToken ct)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync(ct);
        var result = await conn.ExecuteScalarAsync<int>(new CommandDefinition("SELECT 1;", cancellationToken: ct));
        return result == 1;
    }

    private sealed class ExportJobRow
    {
        public Guid Id { get; set; }
        public string Format { get; set; } = string.Empty;
        public string Filters_Json { get; set; } = "{}";
        public string Status { get; set; } = string.Empty;
        public int Total_Rows { get; set; }
        public int Processed_Rows { get; set; }
        public int Attempt_Count { get; set; }
        public int Max_Attempts { get; set; }
        public string? File_Path { get; set; }
        public string? Error_Message { get; set; }
        public DateTimeOffset Created_At { get; set; }
        public DateTimeOffset? Started_At { get; set; }
        public DateTimeOffset? Completed_At { get; set; }

        public ExportJobResponse ToResponse() => new(
            Id,
            Enum.Parse<ExportFormat>(Format, ignoreCase: true),
            JsonSerializer.Deserialize<ExportFilters>(Filters_Json, JsonOptions) ?? new ExportFilters(),
            Enum.Parse<ExportJobStatus>(Status, ignoreCase: true),
            Total_Rows,
            Processed_Rows,
            Attempt_Count,
            Max_Attempts,
            File_Path,
            Error_Message,
            Created_At,
            Started_At,
            Completed_At);
    }
}
