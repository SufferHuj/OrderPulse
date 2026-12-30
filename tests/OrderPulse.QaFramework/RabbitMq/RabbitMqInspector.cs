using System.Text;
using OrderPulse.QaFramework.Polling;
using RabbitMQ.Client;

namespace OrderPulse.QaFramework.RabbitMq;

public sealed record DlqCapturedMessage(
    string? MessageId,
    string RoutingKey,
    string RawBody);

public sealed class RabbitMqInspector : IAsyncDisposable
{
    public const string EventsExchange = "orderpulse.events";
    public const string DeadLetterExchange = "orderpulse.dlx";
    public const string FulfillmentQueue = "orderpulse.fulfillment.queue";
    public const string FulfillmentDlq = "orderpulse.fulfillment.dlq";

    private readonly ConnectionFactory _factory;
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    private IConnection? _connection;

    public RabbitMqInspector(string host, int port, string userName, string password, string virtualHost = "/")
    {
        _factory = new ConnectionFactory
        {
            HostName = host,
            Port = port,
            UserName = userName,
            Password = password,
            VirtualHost = virtualHost
        };
    }

    public async Task VerifyTopologyExistsAsync(CancellationToken ct = default)
    {
        var conn = await GetConnectionAsync(ct);
        await using var channel = await conn.CreateChannelAsync(cancellationToken: ct);

        await channel.ExchangeDeclarePassiveAsync(EventsExchange, ct);
        await channel.ExchangeDeclarePassiveAsync(DeadLetterExchange, ct);
        await channel.QueueDeclarePassiveAsync(FulfillmentQueue, ct);
        await channel.QueueDeclarePassiveAsync(FulfillmentDlq, ct);
    }

    public async Task<uint> GetQueueMessageCountAsync(string queueName, CancellationToken ct = default)
    {
        var conn = await GetConnectionAsync(ct);
        await using var channel = await conn.CreateChannelAsync(cancellationToken: ct);
        var ok = await channel.QueueDeclarePassiveAsync(queueName, ct);
        return ok.MessageCount;
    }

    public async Task PublishRawEventAsync(
        string routingKey,
        string? messageId,
        string rawBody,
        CancellationToken ct = default)
    {
        var conn = await GetConnectionAsync(ct);
        await using var channel = await conn.CreateChannelAsync(cancellationToken: ct);

        var props = new BasicProperties
        {
            ContentType = "application/json",
            Persistent = true
        };

        if (messageId is not null)
        {
            props.MessageId = messageId;
        }

        await channel.BasicPublishAsync(
            exchange: EventsExchange,
            routingKey: routingKey,
            mandatory: false,
            basicProperties: props,
            body: Encoding.UTF8.GetBytes(rawBody),
            cancellationToken: ct);
    }

    public async Task<DlqCapturedMessage> WaitForDlqMessageAsync(
        Func<DlqCapturedMessage, bool> predicate,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        var conn = await GetConnectionAsync(ct);
        await using var channel = await conn.CreateChannelAsync(cancellationToken: ct);

        return await BoundedPoller.WaitForAsync(
            async token =>
            {
                var result = await channel.BasicGetAsync(FulfillmentDlq, autoAck: false, token);
                if (result is null)
                {
                    return (false, (DlqCapturedMessage?)null);
                }

                var captured = new DlqCapturedMessage(
                    result.BasicProperties.MessageId,
                    result.RoutingKey,
                    Encoding.UTF8.GetString(result.Body.Span));

                if (predicate(captured))
                {
                    await channel.BasicAckAsync(result.DeliveryTag, multiple: false, token);
                    return (true, captured);
                }

                await channel.BasicNackAsync(result.DeliveryTag, multiple: false, requeue: true, token);
                return (false, (DlqCapturedMessage?)null);
            },
            timeout,
            TimeSpan.FromMilliseconds(35),
            () => $"Timed out after {timeout.TotalSeconds:0.##}s waiting for matching message in '{FulfillmentDlq}'.",
            ct);
    }

    private async Task<IConnection> GetConnectionAsync(CancellationToken ct)
    {
        if (_connection is { IsOpen: true })
        {
            return _connection;
        }

        await _connectionLock.WaitAsync(ct);
        try
        {
            if (_connection is { IsOpen: true })
            {
                return _connection;
            }

            if (_connection is not null)
            {
                await _connection.DisposeAsync();
            }

            _connection = await _factory.CreateConnectionAsync("orderpulse-qa-inspector", ct);
            return _connection;
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            try
            {
                await _connection.CloseAsync();
            }
            catch
            {
                // Ignore close failures during teardown.
            }

            await _connection.DisposeAsync();
        }

        _connectionLock.Dispose();
    }
}
