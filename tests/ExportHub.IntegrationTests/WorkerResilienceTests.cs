using System.Net;
using ExportHub.Contracts;

namespace ExportHub.IntegrationTests;

[Collection(ExportHubCollection.Name)]
public sealed class WorkerResilienceTests(ExportHubFixture hub)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task Worker_ResumesQueuedJob_AfterDatabaseOutage()
    {
        // Let the relay drain jobs left by other tests, so the queue holds only this one.
        await using (await hub.StartWorkerAsync())
        {
            await RunExportAsync(ExportFormat.Csv);
        }

        var jobId = await hub.QueueExportAsync(ExportFormat.Csv);
        await hub.WaitForReadyMessagesAsync(1, Timeout);

        await hub.SetDatabaseAvailableAsync(false);
        await using var worker = await hub.StartWorkerAsync();
        try
        {
            await hub.WaitForReadyMessagesAsync(0, Timeout);
            await Task.Delay(TimeSpan.FromSeconds(1)); // time for the claim to fail
        }
        finally
        {
            await hub.SetDatabaseAvailableAsync(true);
        }

        var job = await hub.WaitForJobAsync(jobId, j => j.Status == "Completed", Timeout);

        Assert.Equal("Completed", job?.Status);
    }

    [Fact]
    public async Task JobCancelledWhileFileIsBeingSaved_StaysCancelled_AndLeavesNoFile()
    {
        await using var worker = await hub.StartWorkerAsync();
        var jobId = await hub.QueueExportAsync(ExportFormat.Xlsx);

        // All rows are read but the workbook is still being written to disk.
        await hub.WaitForJobAsync(jobId, j => j.ProcessedRows == 5000, Timeout);
        using var cancel = await hub.Client.PostAsync($"/api/v1/exports/{jobId}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);

        // The worker handles one message at a time, so once this job is done the cancelled one is too.
        await RunExportAsync(ExportFormat.Csv);

        var job = await hub.GetJobAsync(jobId);
        Assert.Equal("Cancelled", job?.Status);
        Assert.Empty(Directory.GetFiles(hub.StoragePath, $"*{jobId:N}*"));
    }

    private async Task RunExportAsync(ExportFormat format)
    {
        var jobId = await hub.QueueExportAsync(format);
        var job = await hub.WaitForJobAsync(jobId, j => j.Status == "Completed", Timeout);
        Assert.Equal("Completed", job?.Status);
    }
}
