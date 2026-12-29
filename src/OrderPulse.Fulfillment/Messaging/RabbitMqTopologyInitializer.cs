using OrderPulse.Fulfillment.Contracts;
using OrderPulse.Fulfillment.Options;
using RabbitMQ.Client;

namespace OrderPulse.Fulfillment.Messaging;

public static class RabbitMqTopologyInitializer
{
    public static ConnectionFactory CreateFactory(RabbitMqOptions options)
    {
        return new ConnectionFactory
        {
            HostName = options.Host,
            Port = options.Port,
            UserName = options.UserName,
            Password = options.Password,
            VirtualHost = string.IsNullOrWhiteSpace(options.VirtualHost) ? "/" : options.VirtualHost,
            AutomaticRecoveryEnabled = true,
            NetworkRecoveryInterval = TimeSpan.FromSeconds(3)
        };
    }

    public static async Task EnsureTopologyAsync(IChannel channel, CancellationToken cancellationToken = default)
    {
        await channel.ExchangeDeclareAsync(
            exchange: MessagingTopology.EventsExchange,
            type: ExchangeType.Topic,
            durable: true,
            autoDelete: false,
            arguments: null,
            cancellationToken: cancellationToken);

        await channel.ExchangeDeclareAsync(
            exchange: MessagingTopology.DeadLetterExchange,
            type: ExchangeType.Direct,
            durable: true,
            autoDelete: false,
            arguments: null,
            cancellationToken: cancellationToken);

        await channel.QueueDeclareAsync(
            queue: MessagingTopology.FulfillmentDlq,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null,
            cancellationToken: cancellationToken);

        await channel.QueueBindAsync(
            queue: MessagingTopology.FulfillmentDlq,
            exchange: MessagingTopology.DeadLetterExchange,
            routingKey: MessagingTopology.DeadLetterRoutingKey,
            arguments: null,
            cancellationToken: cancellationToken);

        var mainQueueArgs = new Dictionary<string, object?>
        {
            ["x-dead-letter-exchange"] = MessagingTopology.DeadLetterExchange,
            ["x-dead-letter-routing-key"] = MessagingTopology.DeadLetterRoutingKey
        };

        await channel.QueueDeclareAsync(
            queue: MessagingTopology.FulfillmentQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: mainQueueArgs,
            cancellationToken: cancellationToken);

        await channel.QueueBindAsync(
            queue: MessagingTopology.FulfillmentQueue,
            exchange: MessagingTopology.EventsExchange,
            routingKey: MessagingTopology.OrderBindingPattern,
            arguments: null,
            cancellationToken: cancellationToken);
    }

    public static async ValueTask SafeDisposeAsync(IChannel? channel, IConnection? connection)
    {
        if (channel is not null)
        {
            try
            {
                await channel.CloseAsync(CancellationToken.None);
            }
            catch
            {
                // Ignore channel close errors during reconnect/shutdown.
            }

            await channel.DisposeAsync();
        }

        if (connection is not null)
        {
            try
            {
                await connection.CloseAsync(CancellationToken.None);
            }
            catch
            {
                // Ignore connection close errors during reconnect/shutdown.
            }

            await connection.DisposeAsync();
        }
    }
}
