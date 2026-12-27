using ExportHub.Contracts;

namespace ExportHub.IntegrationTests;

[Collection(ExportHubCollection.Name)]
public sealed class LeaseOwnershipTests(ExportHubFixture hub)
{
    [Fact]
    public async Task WorkerThatLostItsLease_CannotChangeTheJob()
    {
        var repository = hub.CreateWorkerRepository();
        var ct = CancellationToken.None;
        var jobId = await hub.QueueExportAsync(ExportFormat.Csv);

        // The first lease expires at once, as if that worker had stalled, and a second worker takes over.
        var (stalled, _) = await repository.TryClaimAsync(jobId, "stalled", TimeSpan.Zero, ct);
        var (current, _) = await repository.TryClaimAsync(jobId, "current", TimeSpan.FromMinutes(2), ct);
        Assert.NotNull(stalled);
        Assert.NotNull(current);

        Assert.False(await repository.MarkCompletedAsync(jobId, "stalled", "stale.csv", 1, ct));
        Assert.False(await repository.MarkPendingForRetryAsync(jobId, "stalled", "stale", ct));
        Assert.False(await repository.MarkFailedAsync(jobId, "stalled", "stale", ct));
        Assert.Equal("Processing", (await hub.GetJobAsync(jobId))?.Status);

        Assert.True(await repository.MarkCompletedAsync(jobId, "current", "current.csv", 1, ct));
        Assert.Equal("Completed", (await hub.GetJobAsync(jobId))?.Status);
    }
}
