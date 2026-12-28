using System.Text;
using System.Text.Json;
using ExportHub.Contracts;
using ExportHub.Worker.Data;
using ExportHub.Worker.Options;
using ExportHub.Worker.Writers;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace ExportHub.Worker.Services;

public sealed class ExportConsumerService(
    WorkerJobRepository repository,
    IOptions<RabbitMqOptions> rabbitOptions,
    IOptions<WorkerOptions> workerOptions,
    ILogger<ExportConsumerService> logger) : BackgroundService
{
    private const string AbandonedJobError = "The worker stopped responding during the last allowed attempt.";
    private static readonly TimeSpan RequeueDelay = TimeSpan.FromSeconds(2);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _workerId = $"{Environment.MachineName}-{Guid.NewGuid().ToString("N")[..8]}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Directory.CreateDirectory(workerOptions.Value.StorageRootPath);

        while (!stoppingToken.IsCancellationRequested)
        {
            IConnection? connection = null;
            IChannel? channel = null;

            try
            {
                var opt = rabbitOptions.Value;
                var factory = new ConnectionFactory
                {
                    HostName = opt.Host,
                    Port = opt.Port,
                    UserName = opt.Username,
                    Password = opt.Password,
                    VirtualHost = opt.VirtualHost,
                    AutomaticRecoveryEnabled = true
                };

                connection = await factory.CreateConnectionAsync($"exporthub-worker-{_workerId}", stoppingToken);
                channel = await connection.CreateChannelAsync(
                    new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
                    stoppingToken);

                await RabbitMqTopology.DeclareAsync(channel, stoppingToken);
                await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 1, global: false, cancellationToken: stoppingToken);

                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += async (_, ea) =>
                {
                    await HandleDeliveryAsync(channel, ea, stoppingToken);
                };

                await channel.BasicConsumeAsync(
                    queue: RabbitMqConstants.MainQueue,
                    autoAck: false,
                    consumer: consumer,
                    cancellationToken: stoppingToken);

                logger.LogInformation("Worker {WorkerId} listening on {Queue}.", _workerId, RabbitMqConstants.MainQueue);
                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Worker connection loop error; retrying in 3s.");
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
            finally
            {
                if (channel is not null) await channel.DisposeAsync();
                if (connection is not null) await connection.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// Settles the delivery even when processing fails unexpectedly, e.g. while the database is down.
    /// With <c>prefetch = 1</c>, a message left unsettled would stop this worker from receiving any other.
    /// </summary>
    private async Task HandleDeliveryAsync(IChannel channel, BasicDeliverEventArgs ea, CancellationToken stoppingToken)
    {
        try
        {
            await HandleMessageAsync(channel, ea, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Closing the channel on shutdown returns the message to the queue.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not process delivery {DeliveryTag}; requeueing in {Delay}.", ea.DeliveryTag, RequeueDelay);
            try
            {
                await Task.Delay(RequeueDelay, stoppingToken);
                await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: true, cancellationToken: stoppingToken);
            }
            catch (Exception nackEx)
            {
                logger.LogWarning(nackEx, "Could not requeue delivery {DeliveryTag}; the broker redelivers it once the channel closes.", ea.DeliveryTag);
            }
        }
    }

    private async Task HandleMessageAsync(IChannel channel, BasicDeliverEventArgs ea, CancellationToken stoppingToken)
    {
        ExportRequestedMessage? message;
        try
        {
            var json = Encoding.UTF8.GetString(ea.Body.Span);
            message = JsonSerializer.Deserialize<ExportRequestedMessage>(json, JsonOptions);
            if (message is null)
            {
                await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
                return;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Malformed message received; acknowledging to drop poison payload.");
            await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
            return;
        }

        // Unique per attempt: identifies the lease and keeps attempts from sharing output files.
        var attemptId = Guid.NewGuid().ToString("N")[..8];
        var leaseOwner = $"{_workerId}-{attemptId}";
        var leaseDuration = TimeSpan.FromSeconds(Math.Max(30, workerOptions.Value.LeaseSeconds));
        var (job, currentStatus) = await repository.TryClaimAsync(message.JobId, leaseOwner, leaseDuration, stoppingToken);

        if (job is null)
        {
            if (currentStatus is ExportJobStatus.Completed or ExportJobStatus.Cancelled or ExportJobStatus.Failed or null)
            {
                logger.LogInformation("Skipping job {JobId} (current status: {Status}); acking duplicate delivery.", message.JobId, currentStatus);
                await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
            }
            else if (await repository.FailAbandonedJobAsync(message.JobId, AbandonedJobError, stoppingToken) is { } attempts)
            {
                logger.LogError("Job {JobId} was abandoned on its last attempt ({Attempts}); routing to DLQ.", message.JobId, attempts);
                await PublishAsync(
                    channel, RabbitMqConstants.DeadLetterExchange, RabbitMqConstants.DeadLetterRoutingKey,
                    message.JobId, attempts, stoppingToken);
                await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
            }
            else
            {
                logger.LogInformation("Job {JobId} is leased by another worker; requeueing after brief pause.", message.JobId);
                await Task.Delay(TimeSpan.FromMilliseconds(500), stoppingToken);
                await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: true, cancellationToken: stoppingToken);
            }
            return;
        }

        string? tempPath = null;
        try
        {
            var totalRows = await repository.CountMatchingOrdersAsync(job.Filters, stoppingToken);
            await repository.SetTotalRowsAsync(job.Id, totalRows, stoppingToken);

            var ext = job.Format == ExportFormat.Xlsx ? ".xlsx" : ".csv";
            var fileName = $"orders-{job.Id:N}-{attemptId}{ext}";
            var finalPath = Path.Combine(workerOptions.Value.StorageRootPath, fileName);
            tempPath = $"{finalPath}.tmp";

            var batchSize = Math.Clamp(workerOptions.Value.BatchSize, 50, 5000);
            var processedRows = 0;
            long lastId = 0;

            await using (var writer = ExportWriterFactory.Create(job.Format, tempPath))
            {
                while (true)
                {
                    stoppingToken.ThrowIfCancellationRequested();

                    var batch = await repository.FetchOrderBatchAsync(job.Filters, lastId, batchSize, stoppingToken);
                    if (batch.Count == 0) break;

                    await writer.WriteBatchAsync(batch, stoppingToken);
                    lastId = batch[^1].Id;
                    processedRows += batch.Count;

                    // Small delay when simulating failure or demonstrating live progress in UI
                    if (job.Filters.SimulateFailure && processedRows >= Math.Min(totalRows, batchSize))
                    {
                        throw new InvalidOperationException("Simulated transient failure — routed through retry/DLQ.");
                    }

                    var cancelled = await repository.UpdateProgressAndCheckCancelledAsync(
                        job.Id, leaseOwner, processedRows, leaseDuration, stoppingToken);
                    if (cancelled)
                    {
                        logger.LogInformation("Job {JobId} cancelled during batch processing; cleaning up temp file.", job.Id);
                        TryDelete(tempPath);
                        await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
                        return;
                    }
                }

                // Handle empty result set when simulateFailure is checked
                if (job.Filters.SimulateFailure)
                {
                    throw new InvalidOperationException("Simulated transient failure — routed through retry/DLQ.");
                }

                await writer.CompleteAsync(stoppingToken);
            }

            File.Move(tempPath, finalPath, overwrite: true);
            tempPath = null;

            var completed = await repository.MarkCompletedAsync(job.Id, leaseOwner, fileName, processedRows, stoppingToken);
            if (!completed)
            {
                logger.LogInformation("Job {JobId} was cancelled or taken over before completion; discarding its file.", job.Id);
                TryDelete(finalPath);
                await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
                return;
            }

            await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
            logger.LogInformation("Completed job {JobId}: {Rows} rows -> {FileName} (attempt {Attempt}/{Max}).",
                job.Id, processedRows, fileName, job.AttemptCount, job.MaxAttempts);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            TryDelete(tempPath);
            logger.LogInformation("Graceful shutdown during job {JobId}; releasing lease and requeueing.", job.Id);
            await repository.ReleaseLeaseAsync(job.Id, leaseOwner, CancellationToken.None);
            await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: true, cancellationToken: CancellationToken.None);
        }
        catch (Exception ex)
        {
            TryDelete(tempPath);
            var decision = RetryPolicy.Decide(job.AttemptCount, job.MaxAttempts);

            bool stillOwned;
            if (decision.ShouldRetry)
            {
                logger.LogWarning(ex, "Job {JobId} failed attempt {Attempt}/{Max}; scheduling retry in {Delay} via {RoutingKey}.",
                    job.Id, job.AttemptCount, job.MaxAttempts, decision.Delay, decision.RoutingKey);
                stillOwned = await repository.MarkPendingForRetryAsync(job.Id, leaseOwner, ex.Message, stoppingToken);
            }
            else
            {
                logger.LogError(ex, "Job {JobId} exhausted {Max} attempts; routing to DLQ.", job.Id, job.MaxAttempts);
                stillOwned = await repository.MarkFailedAsync(job.Id, leaseOwner, ex.Message, stoppingToken);
            }

            if (!stillOwned)
            {
                logger.LogInformation("Job {JobId} was cancelled or taken over; dropping the failed attempt.", job.Id);
                await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
                return;
            }

            await PublishAsync(channel, decision.Exchange, decision.RoutingKey, job.Id, job.AttemptCount, stoppingToken);
            await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
        }
    }

    private static async Task PublishAsync(
        IChannel channel, string exchange, string routingKey, Guid jobId, int attempt, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new ExportRequestedMessage(jobId, DateTimeOffset.UtcNow, attempt), JsonOptions);
        var props = new BasicProperties
        {
            Persistent = true,
            ContentType = "application/json",
            MessageId = Guid.NewGuid().ToString()
        };

        await channel.BasicPublishAsync(
            exchange: exchange,
            routingKey: routingKey,
            mandatory: true,
            basicProperties: props,
            body: Encoding.UTF8.GetBytes(payload),
            cancellationToken: ct);
    }

    private static void TryDelete(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best-effort cleanup */ }
    }
}
