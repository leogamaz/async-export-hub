namespace ExportHub.Contracts;

public sealed record ExportFilters(
    DateOnly? FromDate = null,
    DateOnly? ToDate = null,
    OrderStatus? Status = null,
    OrderRegion? Region = null,
    bool SimulateFailure = false);

public sealed record CreateExportRequest(
    ExportFormat Format,
    DateOnly? FromDate = null,
    DateOnly? ToDate = null,
    OrderStatus? Status = null,
    OrderRegion? Region = null,
    bool SimulateFailure = false,
    string? IdempotencyKey = null);

public sealed record ExportJobResponse(
    Guid Id,
    ExportFormat Format,
    ExportFilters Filters,
    ExportJobStatus Status,
    int TotalRows,
    int ProcessedRows,
    int AttemptCount,
    int MaxAttempts,
    string? FilePath,
    string? ErrorMessage,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt)
{
    public int ProgressPercent => TotalRows <= 0
        ? (Status == ExportJobStatus.Completed ? 100 : 0)
        : Math.Clamp((int)Math.Round(ProcessedRows * 100.0 / TotalRows), 0, 100);
}

public sealed record ExportSummaryResponse(
    int Total,
    int Active,
    int Completed,
    int Failed,
    int Cancelled);

public sealed record ExportJobListResponse(
    IReadOnlyList<ExportJobResponse> Items,
    int TotalCount,
    int Page,
    int PageSize,
    ExportSummaryResponse Summary);

public sealed record OrderRow(
    long Id,
    string OrderNumber,
    string CustomerName,
    string CustomerEmail,
    string Status,
    string Region,
    decimal TotalAmount,
    DateTimeOffset CreatedAt);

public sealed record ExportRequestedMessage(
    Guid JobId,
    DateTimeOffset RequestedAt,
    int RetryAttempt = 0);
