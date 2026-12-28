using ExportHub.Contracts;

namespace ExportHub.IntegrationTests;

[Collection(ExportHubCollection.Name)]
public sealed class AttemptLimitTests(ExportHubFixture hub)
{
    private const int MaxAttempts = 3;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task JobWhoseWorkerCrashedOnEveryAttempt_FailsAndGoesToTheDeadLetterQueue()
    {
        var repository = hub.CreateWorkerRepository();
        var jobId = await hub.QueueExportAsync(ExportFormat.Csv);

        // A crashed worker reports nothing: it only leaves a lease that expires.
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var (job, _) = await repository.TryClaimAsync(jobId, $"crashed-{attempt}", TimeSpan.Zero, CancellationToken.None);
            Assert.Equal(attempt, job?.AttemptCount);
        }

        await using var worker = await hub.StartWorkerAsync();
        var result = await hub.WaitForJobAsync(jobId, j => j.Status is "Failed" or "Completed", Timeout);

        Assert.Equal("Failed", result?.Status);
        Assert.Equal(MaxAttempts, result?.AttemptCount);
        await hub.WaitForReadyMessagesAsync(1, Timeout, RabbitMqConstants.DeadLetterQueue);
    }

    [Fact]
    public async Task GracefulShutdown_DoesNotConsumeAnAttempt()
    {
        var repository = hub.CreateWorkerRepository();
        var ct = CancellationToken.None;
        var jobId = await hub.QueueExportAsync(ExportFormat.Csv);

        for (var shutdown = 1; shutdown <= MaxAttempts + 1; shutdown++)
        {
            var (job, _) = await repository.TryClaimAsync(jobId, "stopping", TimeSpan.FromMinutes(2), ct);
            Assert.Equal(1, job?.AttemptCount);
            await repository.ReleaseLeaseAsync(jobId, "stopping", ct);
        }
    }
}
