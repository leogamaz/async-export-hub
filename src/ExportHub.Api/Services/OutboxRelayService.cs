using System.Text;
using ExportHub.Api.Data;
using ExportHub.Api.Options;
using ExportHub.Contracts;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace ExportHub.Api.Services;

public sealed class OutboxRelayService(
    ExportJobRepository repository,
    IOptions<RabbitMqOptions> rabbitOptions,
    ILogger<OutboxRelayService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var opt = rabbitOptions.Value;
        IConnection? connection = null;
        IChannel? channel = null;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (connection is null || !connection.IsOpen || channel is null || !channel.IsOpen)
                {
                    if (channel is not null) await channel.DisposeAsync();
                    if (connection is not null) await connection.DisposeAsync();

                    var factory = new ConnectionFactory
                    {
                        HostName = opt.Host,
                        Port = opt.Port,
                        UserName = opt.Username,
                        Password = opt.Password,
                        VirtualHost = opt.VirtualHost,
                        AutomaticRecoveryEnabled = true
                    };

                    connection = await factory.CreateConnectionAsync("exporthub-api-outbox", stoppingToken);
                    channel = await connection.CreateChannelAsync(
                        new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
                        stoppingToken);

                    await RabbitMqTopology.DeclareAsync(channel, stoppingToken);
                    logger.LogInformation("Outbox relay connected to RabbitMQ at {Host}:{Port}.", opt.Host, opt.Port);
                }

                var pending = await repository.GetPendingOutboxBatchAsync(25, stoppingToken);
                if (pending.Count == 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                    continue;
                }

                foreach (var msg in pending)
                {
                    try
                    {
                        var body = Encoding.UTF8.GetBytes(msg.PayloadJson);
                        var props = new BasicProperties
                        {
                            Persistent = true,
                            ContentType = "application/json",
                            MessageId = msg.Id.ToString(),
                            Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                        };

                        await channel.BasicPublishAsync(
                            exchange: RabbitMqConstants.MainExchange,
                            routingKey: RabbitMqConstants.MainRoutingKey,
                            mandatory: true,
                            basicProperties: props,
                            body: body,
                            cancellationToken: stoppingToken);

                        await repository.MarkOutboxPublishedAsync(msg.Id, stoppingToken);
                        logger.LogInformation("Published outbox message {MessageId} for job {JobId}.", msg.Id, msg.JobId);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogWarning(ex, "Failed to publish outbox message {MessageId}; will retry.", msg.Id);
                        await repository.MarkOutboxFailedAsync(msg.Id, ex.Message, stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Outbox relay loop error; retrying in 3s.");
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
        }

        if (channel is not null) await channel.DisposeAsync();
        if (connection is not null) await connection.DisposeAsync();
    }
}
