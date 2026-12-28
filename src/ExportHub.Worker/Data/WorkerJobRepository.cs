using System.Text.Json;
using Dapper;
using ExportHub.Contracts;
using ExportHub.Worker.Options;
using Microsoft.Extensions.Options;
using Npgsql;

namespace ExportHub.Worker.Data;

public sealed record ClaimedJob(
    Guid Id,
    ExportFormat Format,
    ExportFilters Filters,
    ExportJobStatus Status,
    int AttemptCount,
    int MaxAttempts);

public sealed class WorkerJobRepository(IOptions<DatabaseOptions> options)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private NpgsqlConnection CreateConnection() => new(options.Value.ConnectionString);

    public async Task<(ClaimedJob? Job, ExportJobStatus? CurrentStatus)> TryClaimAsync(
        Guid jobId,
        string leaseOwner,
        TimeSpan leaseDuration,
        CancellationToken ct)
    {
        await using var conn = CreateConnection();
        var now = DateTimeOffset.UtcNow;
        var leaseExpires = now.Add(leaseDuration);

        const string claimSql = """
            UPDATE export_jobs
            SET status = 'Processing',
                lease_owner = @LeaseOwner,
                lease_expires_at = @LeaseExpires,
                attempt_count = attempt_count + 1,
                started_at = COALESCE(started_at, @Now),
                error_message = NULL
            WHERE id = @JobId
              AND status IN ('Pending', 'Processing')
              AND (lease_expires_at IS NULL OR lease_expires_at <= @Now)
              AND attempt_count < max_attempts
            RETURNING id, format, filters_json::text AS filters_json, status, attempt_count, max_attempts;
            """;

        var row = await conn.QuerySingleOrDefaultAsync<ClaimRow>(new CommandDefinition(
            claimSql,
            new { JobId = jobId, LeaseOwner = leaseOwner, LeaseExpires = leaseExpires, Now = now },
            cancellationToken: ct));

        if (row is not null)
        {
            var claimed = new ClaimedJob(
                row.Id,
                Enum.Parse<ExportFormat>(row.Format, ignoreCase: true),
                JsonSerializer.Deserialize<ExportFilters>(row.Filters_Json, JsonOptions) ?? new ExportFilters(),
                Enum.Parse<ExportJobStatus>(row.Status, ignoreCase: true),
                row.Attempt_Count,
                row.Max_Attempts);
            return (claimed, claimed.Status);
        }

        var statusText = await conn.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT status FROM export_jobs WHERE id = @JobId;",
            new { JobId = jobId },
            cancellationToken: ct));

        if (statusText is not null && Enum.TryParse<ExportJobStatus>(statusText, ignoreCase: true, out var parsed))
        {
            return (null, parsed);
        }

        return (null, null);
    }

    /// <summary>
    /// Fails a job whose last attempt ended without reporting back, e.g. because the worker crashed.
    /// Returns the number of attempts made, or null when the job is still leased or has attempts left.
    /// </summary>
    public async Task<int?> FailAbandonedJobAsync(Guid jobId, string errorMessage, CancellationToken ct)
    {
        await using var conn = CreateConnection();
        return await conn.ExecuteScalarAsync<int?>(new CommandDefinition(
            """
            UPDATE export_jobs
            SET status = 'Failed',
                lease_owner = NULL,
                lease_expires_at = NULL,
                error_message = @ErrorMessage,
                completed_at = @Now
            WHERE id = @JobId
              AND status = 'Processing'
              AND (lease_expires_at IS NULL OR lease_expires_at <= @Now)
              AND attempt_count >= max_attempts
            RETURNING attempt_count;
            """,
            new { JobId = jobId, ErrorMessage = errorMessage, Now = DateTimeOffset.UtcNow },
            cancellationToken: ct));
    }

    public async Task<int> CountMatchingOrdersAsync(ExportFilters filters, CancellationToken ct)
    {
        await using var conn = CreateConnection();
        var (whereSql, parameters) = BuildOrderFilter(filters);
        var sql = $"SELECT COUNT(*)::int FROM orders {whereSql};";
        return await conn.ExecuteScalarAsync<int>(new CommandDefinition(sql, parameters, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<OrderRow>> FetchOrderBatchAsync(
        ExportFilters filters,
        long lastId,
        int batchSize,
        CancellationToken ct)
    {
        await using var conn = CreateConnection();
        var (whereSql, parameters) = BuildOrderFilter(filters, lastId);
        parameters.Add("BatchSize", batchSize);

        var sql = $"""
            SELECT id AS Id,
                   order_number AS OrderNumber,
                   customer_name AS CustomerName,
                   customer_email AS CustomerEmail,
                   status AS Status,
                   region AS Region,
                   total_amount AS TotalAmount,
                   created_at AS CreatedAt
            FROM orders
            {whereSql}
            ORDER BY id
            LIMIT @BatchSize;
            """;

        var rows = await conn.QueryAsync<OrderDbRow>(new CommandDefinition(sql, parameters, cancellationToken: ct));
        return rows.Select(r => new OrderRow(
            r.Id,
            r.OrderNumber,
            r.CustomerName,
            r.CustomerEmail,
            r.Status,
            r.Region,
            r.TotalAmount,
            new DateTimeOffset(DateTime.SpecifyKind(r.CreatedAt, DateTimeKind.Utc))))
            .ToList();
    }

    private sealed class OrderDbRow
    {
        public long Id { get; set; }
        public string OrderNumber { get; set; } = string.Empty;
        public string CustomerName { get; set; } = string.Empty;
        public string CustomerEmail { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string Region { get; set; } = string.Empty;
        public decimal TotalAmount { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    public async Task SetTotalRowsAsync(Guid jobId, int totalRows, CancellationToken ct)
    {
        await using var conn = CreateConnection();
        await conn.ExecuteAsync(new CommandDefinition(
            "UPDATE export_jobs SET total_rows = @TotalRows, processed_rows = 0 WHERE id = @JobId;",
            new { JobId = jobId, TotalRows = totalRows },
            cancellationToken: ct));
    }

    public async Task<bool> UpdateProgressAndCheckCancelledAsync(
        Guid jobId,
        string leaseOwner,
        int processedRows,
        TimeSpan leaseDuration,
        CancellationToken ct)
    {
        await using var conn = CreateConnection();
        var status = await conn.ExecuteScalarAsync<string?>(new CommandDefinition(
            """
            UPDATE export_jobs
            SET processed_rows = @ProcessedRows,
                lease_expires_at = @LeaseExpires
            WHERE id = @JobId
              AND status = 'Processing'
              AND lease_owner = @LeaseOwner
            RETURNING status;
            """,
            new
            {
                JobId = jobId,
                LeaseOwner = leaseOwner,
                ProcessedRows = processedRows,
                LeaseExpires = DateTimeOffset.UtcNow.Add(leaseDuration)
            },
            cancellationToken: ct));

        return status is null; // if not updated, job was cancelled or lease lost
    }

    // The final transitions below only apply while the caller still owns the lease. They return false
    // when the job was cancelled, or taken over by another worker, in the meantime.

    public async Task<bool> MarkCompletedAsync(
        Guid jobId,
        string leaseOwner,
        string filePath,
        int processedRows,
        CancellationToken ct)
    {
        await using var conn = CreateConnection();
        var affected = await conn.ExecuteAsync(new CommandDefinition(
            """
            UPDATE export_jobs
            SET status = 'Completed',
                file_path = @FilePath,
                processed_rows = @ProcessedRows,
                lease_owner = NULL,
                lease_expires_at = NULL,
                error_message = NULL,
                completed_at = @Now
            WHERE id = @JobId
              AND status = 'Processing'
              AND lease_owner = @LeaseOwner;
            """,
            new
            {
                JobId = jobId,
                LeaseOwner = leaseOwner,
                FilePath = filePath,
                ProcessedRows = processedRows,
                Now = DateTimeOffset.UtcNow
            },
            cancellationToken: ct));
        return affected > 0;
    }

    public async Task<bool> MarkPendingForRetryAsync(Guid jobId, string leaseOwner, string errorMessage, CancellationToken ct)
    {
        await using var conn = CreateConnection();
        var affected = await conn.ExecuteAsync(new CommandDefinition(
            """
            UPDATE export_jobs
            SET status = 'Pending',
                lease_owner = NULL,
                lease_expires_at = NULL,
                error_message = @ErrorMessage
            WHERE id = @JobId
              AND status = 'Processing'
              AND lease_owner = @LeaseOwner;
            """,
            new { JobId = jobId, LeaseOwner = leaseOwner, ErrorMessage = Truncate(errorMessage, 500) },
            cancellationToken: ct));
        return affected > 0;
    }

    public async Task<bool> MarkFailedAsync(Guid jobId, string leaseOwner, string errorMessage, CancellationToken ct)
    {
        await using var conn = CreateConnection();
        var affected = await conn.ExecuteAsync(new CommandDefinition(
            """
            UPDATE export_jobs
            SET status = 'Failed',
                lease_owner = NULL,
                lease_expires_at = NULL,
                error_message = @ErrorMessage,
                completed_at = @Now
            WHERE id = @JobId
              AND status = 'Processing'
              AND lease_owner = @LeaseOwner;
            """,
            new
            {
                JobId = jobId,
                LeaseOwner = leaseOwner,
                ErrorMessage = Truncate(errorMessage, 500),
                Now = DateTimeOffset.UtcNow
            },
            cancellationToken: ct));
        return affected > 0;
    }

    /// <summary>Gives the job back on shutdown. The interrupted attempt does not count toward the limit.</summary>
    public async Task ReleaseLeaseAsync(Guid jobId, string leaseOwner, CancellationToken ct)
    {
        await using var conn = CreateConnection();
        await conn.ExecuteAsync(new CommandDefinition(
            """
            UPDATE export_jobs
            SET lease_owner = NULL,
                lease_expires_at = NULL,
                attempt_count = attempt_count - 1
            WHERE id = @JobId
              AND lease_owner = @LeaseOwner
              AND status = 'Processing';
            """,
            new { JobId = jobId, LeaseOwner = leaseOwner },
            cancellationToken: ct));
    }

    private static (string WhereSql, DynamicParameters Parameters) BuildOrderFilter(ExportFilters filters, long? lastId = null)
    {
        var clauses = new List<string>();
        var parameters = new DynamicParameters();

        if (lastId.HasValue)
        {
            clauses.Add("id > @LastId");
            parameters.Add("LastId", lastId.Value);
        }

        if (filters.FromDate.HasValue)
        {
            clauses.Add("created_at >= @FromDate");
            parameters.Add("FromDate", filters.FromDate.Value.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        }

        if (filters.ToDate.HasValue)
        {
            clauses.Add("created_at < @ToDateExclusive");
            parameters.Add("ToDateExclusive", filters.ToDate.Value.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        }

        if (filters.Status.HasValue)
        {
            clauses.Add("status = @Status");
            parameters.Add("Status", filters.Status.Value.ToString());
        }

        if (filters.Region.HasValue)
        {
            clauses.Add("region = @Region");
            parameters.Add("Region", filters.Region.Value.ToString());
        }

        var whereSql = clauses.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", clauses);
        return (whereSql, parameters);
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max];

    private sealed class ClaimRow
    {
        public Guid Id { get; set; }
        public string Format { get; set; } = string.Empty;
        public string Filters_Json { get; set; } = "{}";
        public string Status { get; set; } = string.Empty;
        public int Attempt_Count { get; set; }
        public int Max_Attempts { get; set; }
    }
}
