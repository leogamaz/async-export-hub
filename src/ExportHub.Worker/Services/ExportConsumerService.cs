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
                    await HandleMessageAsync(channel, ea, stoppingToken);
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

        var leaseDuration = TimeSpan.FromSeconds(Math.Max(30, workerOptions.Value.LeaseSeconds));
        var (job, currentStatus) = await repository.TryClaimAsync(message.JobId, _workerId, leaseDuration, stoppingToken);

        if (job is null)
        {
            if (currentStatus is ExportJobStatus.Completed or ExportJobStatus.Cancelled or ExportJobStatus.Failed or null)
            {
                logger.LogInformation("Skipping job {JobId} (current status: {Status}); acking duplicate delivery.", message.JobId, currentStatus);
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
            var fileName = $"orders-{job.Id:N}{ext}";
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
                        job.Id, _workerId, processedRows, leaseDuration, stoppingToken);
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

            await repository.MarkCompletedAsync(job.Id, fileName, processedRows, stoppingToken);
            await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
            logger.LogInformation("Completed job {JobId}: {Rows} rows -> {FileName} (attempt {Attempt}/{Max}).",
                job.Id, processedRows, fileName, job.AttemptCount, job.MaxAttempts);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            TryDelete(tempPath);
            logger.LogInformation("Graceful shutdown during job {JobId}; releasing lease and requeueing.", job.Id);
            await repository.ReleaseLeaseAsync(job.Id, _workerId, CancellationToken.None);
            await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: true, cancellationToken: CancellationToken.None);
        }
        catch (Exception ex)
        {
            TryDelete(tempPath);
            var decision = RetryPolicy.Decide(job.AttemptCount, job.MaxAttempts);

            var payload = JsonSerializer.Serialize(
                new ExportRequestedMessage(job.Id, DateTimeOffset.UtcNow, job.AttemptCount),
                JsonOptions);
            var body = Encoding.UTF8.GetBytes(payload);
            var props = new BasicProperties
            {
                Persistent = true,
                ContentType = "application/json",
                MessageId = Guid.NewGuid().ToString()
            };

            if (decision.ShouldRetry)
            {
                logger.LogWarning(ex, "Job {JobId} failed attempt {Attempt}/{Max}; scheduling retry in {Delay} via {RoutingKey}.",
                    job.Id, job.AttemptCount, job.MaxAttempts, decision.Delay, decision.RoutingKey);
                await repository.MarkPendingForRetryAsync(job.Id, ex.Message, stoppingToken);
            }
            else
            {
                logger.LogError(ex, "Job {JobId} exhausted {Max} attempts; routing to DLQ.", job.Id, job.MaxAttempts);
                await repository.MarkFailedAsync(job.Id, ex.Message, stoppingToken);
            }

            await channel.BasicPublishAsync(
                exchange: decision.Exchange,
                routingKey: decision.RoutingKey,
                mandatory: true,
                basicProperties: props,
                body: body,
                cancellationToken: stoppingToken);

            await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
        }
    }

    private static void TryDelete(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best-effort cleanup */ }
    }
}
