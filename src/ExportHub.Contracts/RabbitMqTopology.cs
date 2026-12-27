using RabbitMQ.Client;

namespace ExportHub.Contracts;

public static class RabbitMqTopology
{
    public static async Task DeclareAsync(IChannel channel, CancellationToken cancellationToken = default)
    {
        await channel.ExchangeDeclareAsync(
            exchange: RabbitMqConstants.MainExchange,
            type: ExchangeType.Direct,
            durable: true,
            autoDelete: false,
            cancellationToken: cancellationToken);

        await channel.ExchangeDeclareAsync(
            exchange: RabbitMqConstants.RetryExchange,
            type: ExchangeType.Direct,
            durable: true,
            autoDelete: false,
            cancellationToken: cancellationToken);

        await channel.ExchangeDeclareAsync(
            exchange: RabbitMqConstants.DeadLetterExchange,
            type: ExchangeType.Direct,
            durable: true,
            autoDelete: false,
            cancellationToken: cancellationToken);

        await channel.QueueDeclareAsync(
            queue: RabbitMqConstants.MainQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            cancellationToken: cancellationToken);

        await channel.QueueBindAsync(
            queue: RabbitMqConstants.MainQueue,
            exchange: RabbitMqConstants.MainExchange,
            routingKey: RabbitMqConstants.MainRoutingKey,
            cancellationToken: cancellationToken);

        await channel.QueueDeclareAsync(
            queue: RabbitMqConstants.DeadLetterQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            cancellationToken: cancellationToken);

        await channel.QueueBindAsync(
            queue: RabbitMqConstants.DeadLetterQueue,
            exchange: RabbitMqConstants.DeadLetterExchange,
            routingKey: RabbitMqConstants.DeadLetterRoutingKey,
            cancellationToken: cancellationToken);

        var delays = RetryPolicy.RetryDelays;
        for (var i = 0; i < delays.Count; i++)
        {
            var tier = i + 1;
            var queueName = RabbitMqConstants.GetRetryQueueName(tier);
            var routingKey = RabbitMqConstants.GetRetryRoutingKey(tier);
            var ttlMs = (int)delays[i].TotalMilliseconds;

            var args = new Dictionary<string, object?>
            {
                ["x-message-ttl"] = ttlMs,
                ["x-dead-letter-exchange"] = RabbitMqConstants.MainExchange,
                ["x-dead-letter-routing-key"] = RabbitMqConstants.MainRoutingKey
            };

            await channel.QueueDeclareAsync(
                queue: queueName,
                durable: true,
                exclusive: false,
                autoDelete: false,
                arguments: args,
                cancellationToken: cancellationToken);

            await channel.QueueBindAsync(
                queue: queueName,
                exchange: RabbitMqConstants.RetryExchange,
                routingKey: routingKey,
                cancellationToken: cancellationToken);
        }
    }
}
