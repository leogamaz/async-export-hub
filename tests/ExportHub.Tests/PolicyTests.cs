using ExportHub.Contracts;

namespace ExportHub.Tests;

public sealed class PolicyTests
{
    [Fact]
    public void FilterValidator_Rejects_FromDateAfterToDate()
    {
        var filters = new ExportFilters(
            FromDate: new DateOnly(2026, 5, 10),
            ToDate: new DateOnly(2026, 5, 1));

        var errors = ExportFilterValidator.Validate(filters);

        Assert.Single(errors);
        Assert.Contains("FromDate", errors[0]);
    }

    [Fact]
    public void FilterValidator_Accepts_ValidRequest()
    {
        var request = new CreateExportRequest(
            Format: ExportFormat.Csv,
            FromDate: new DateOnly(2026, 1, 1),
            ToDate: new DateOnly(2026, 12, 31),
            Status: OrderStatus.Paid,
            Region: OrderRegion.North);

        var errors = ExportFilterValidator.Validate(request);

        Assert.Empty(errors);
    }

    [Theory]
    [InlineData(ExportJobStatus.Pending, null, true)]
    [InlineData(ExportJobStatus.Processing, null, true)]
    [InlineData(ExportJobStatus.Completed, null, false)]
    [InlineData(ExportJobStatus.Failed, null, false)]
    [InlineData(ExportJobStatus.Cancelled, null, false)]
    public void StateMachine_CanClaim_RespectsStatusAndLease(ExportJobStatus status, int? leaseOffsetSeconds, bool expected)
    {
        var now = DateTimeOffset.UtcNow;
        DateTimeOffset? expires = leaseOffsetSeconds.HasValue ? now.AddSeconds(leaseOffsetSeconds.Value) : null;

        Assert.Equal(expected, ExportJobStateMachine.CanClaim(status, expires, now));
    }

    [Fact]
    public void StateMachine_CanClaim_BlocksActiveLease_AllowsExpiredLease()
    {
        var now = DateTimeOffset.UtcNow;

        Assert.False(ExportJobStateMachine.CanClaim(ExportJobStatus.Processing, now.AddSeconds(30), now));
        Assert.True(ExportJobStateMachine.CanClaim(ExportJobStatus.Processing, now.AddSeconds(-1), now));
    }

    [Theory]
    [InlineData(ExportJobStatus.Pending, true)]
    [InlineData(ExportJobStatus.Processing, true)]
    [InlineData(ExportJobStatus.Completed, false)]
    [InlineData(ExportJobStatus.Failed, false)]
    [InlineData(ExportJobStatus.Cancelled, false)]
    public void StateMachine_CanCancel(ExportJobStatus status, bool expected) =>
        Assert.Equal(expected, ExportJobStateMachine.CanCancel(status));

    [Theory]
    [InlineData(ExportJobStatus.Failed, true)]
    [InlineData(ExportJobStatus.Cancelled, true)]
    [InlineData(ExportJobStatus.Pending, false)]
    [InlineData(ExportJobStatus.Processing, false)]
    [InlineData(ExportJobStatus.Completed, false)]
    public void StateMachine_CanRetry(ExportJobStatus status, bool expected) =>
        Assert.Equal(expected, ExportJobStateMachine.CanRetry(status));

    [Fact]
    public void RetryPolicy_MapsAttemptsToRetryQueues_ThenDeadLetter()
    {
        var first = RetryPolicy.Decide(1, 3);
        Assert.True(first.ShouldRetry);
        Assert.Equal(RabbitMqConstants.RetryExchange, first.Exchange);
        Assert.Equal("export.retry.1", first.RoutingKey);
        Assert.Equal(TimeSpan.FromSeconds(5), first.Delay);

        var second = RetryPolicy.Decide(2, 3);
        Assert.True(second.ShouldRetry);
        Assert.Equal("export.retry.2", second.RoutingKey);
        Assert.Equal(TimeSpan.FromSeconds(15), second.Delay);

        var exhausted = RetryPolicy.Decide(3, 3);
        Assert.False(exhausted.ShouldRetry);
        Assert.Equal(RabbitMqConstants.DeadLetterExchange, exhausted.Exchange);
        Assert.Equal(RabbitMqConstants.DeadLetterRoutingKey, exhausted.RoutingKey);
        Assert.Null(exhausted.Delay);
    }
}
