namespace ExportHub.Contracts;

public static class ExportFilterValidator
{
    public static IReadOnlyList<string> Validate(ExportFilters filters)
    {
        var errors = new List<string>();

        if (filters.FromDate.HasValue && filters.ToDate.HasValue && filters.FromDate > filters.ToDate)
        {
            errors.Add("FromDate cannot be later than ToDate.");
        }

        if (filters.Status.HasValue && !Enum.IsDefined(filters.Status.Value))
        {
            errors.Add($"Unsupported order status: {filters.Status.Value}.");
        }

        if (filters.Region.HasValue && !Enum.IsDefined(filters.Region.Value))
        {
            errors.Add($"Unsupported order region: {filters.Region.Value}.");
        }

        return errors;
    }

    public static IReadOnlyList<string> Validate(CreateExportRequest request)
    {
        var errors = new List<string>();

        if (!Enum.IsDefined(request.Format))
        {
            errors.Add($"Unsupported export format: {request.Format}.");
        }

        var filters = new ExportFilters(
            request.FromDate,
            request.ToDate,
            request.Status,
            request.Region,
            request.SimulateFailure);

        errors.AddRange(Validate(filters));
        return errors;
    }
}

public static class ExportJobStateMachine
{
    public static bool CanClaim(ExportJobStatus status, DateTimeOffset? leaseExpiresAt, DateTimeOffset now)
    {
        if (status is not (ExportJobStatus.Pending or ExportJobStatus.Processing))
        {
            return false;
        }

        return leaseExpiresAt is null || leaseExpiresAt <= now;
    }

    public static bool CanCancel(ExportJobStatus status) =>
        status is ExportJobStatus.Pending or ExportJobStatus.Processing;

    public static bool CanRetry(ExportJobStatus status) =>
        status is ExportJobStatus.Failed or ExportJobStatus.Cancelled;

    public static bool CanComplete(ExportJobStatus status) =>
        status == ExportJobStatus.Processing;

    public static bool CanFail(ExportJobStatus status) =>
        status is ExportJobStatus.Pending or ExportJobStatus.Processing;
}

public sealed record RetryDecision(
    bool ShouldRetry,
    string Exchange,
    string RoutingKey,
    TimeSpan? Delay);

public static class RetryPolicy
{
    private static readonly TimeSpan[] Delays =
    [
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(45)
    ];

    public static IReadOnlyList<TimeSpan> RetryDelays => Delays;

    public static RetryDecision Decide(int attemptCount, int maxAttempts)
    {
        if (attemptCount < maxAttempts)
        {
            var index = Math.Clamp(attemptCount - 1, 0, Delays.Length - 1);
            var tier = index + 1;
            return new RetryDecision(
                ShouldRetry: true,
                Exchange: RabbitMqConstants.RetryExchange,
                RoutingKey: RabbitMqConstants.GetRetryRoutingKey(tier),
                Delay: Delays[index]);
        }

        return new RetryDecision(
            ShouldRetry: false,
            Exchange: RabbitMqConstants.DeadLetterExchange,
            RoutingKey: RabbitMqConstants.DeadLetterRoutingKey,
            Delay: null);
    }
}

public static class RabbitMqConstants
{
    public const string MainExchange = "exports.exchange";
    public const string MainQueue = "exports.jobs";
    public const string MainRoutingKey = "export.requested";

    public const string RetryExchange = "exports.retry.exchange";
    public const string DeadLetterExchange = "exports.dlx";
    public const string DeadLetterQueue = "exports.dlq";
    public const string DeadLetterRoutingKey = "export.dead";

    public static string GetRetryQueueName(int tier) => $"exports.retry.{tier}";
    public static string GetRetryRoutingKey(int tier) => $"export.retry.{tier}";
}
