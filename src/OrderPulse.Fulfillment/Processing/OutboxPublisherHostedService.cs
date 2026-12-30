using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using OrderPulse.Fulfillment.Contracts;
using OrderPulse.Fulfillment.Messaging;
using OrderPulse.Fulfillment.Options;
using RabbitMQ.Client;

namespace OrderPulse.Fulfillment.Processing;

public interface IOutboxWakeupSignal
{
    void Signal();
    ValueTask WaitForSignalOrTimeoutAsync(TimeSpan timeout, CancellationToken cancellationToken);
}

public sealed class OutboxWakeupSignal : IOutboxWakeupSignal
{
    private readonly Channel<bool> _channel = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = false,
        SingleWriter = false
    });

    public void Signal() => _channel.Writer.TryWrite(true);

    public async ValueTask WaitForSignalOrTimeoutAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            await _channel.Reader.ReadAsync(cts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Periodic poll timeout elapsed.
        }
    }
}

public sealed class OutboxPublisherHostedService : BackgroundService
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly IOptions<RabbitMqOptions> _rabbitOptions;
    private readonly IOutboxWakeupSignal _wakeupSignal;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OutboxPublisherHostedService> _logger;

    public OutboxPublisherHostedService(
        NpgsqlDataSource dataSource,
        IOptions<RabbitMqOptions> rabbitOptions,
        IOutboxWakeupSignal wakeupSignal,
        ILogger<OutboxPublisherHostedService> logger,
        TimeProvider? timeProvider = null)
    {
        _dataSource = dataSource;
        _rabbitOptions = rabbitOptions;
        _wakeupSignal = wakeupSignal;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var factory = RabbitMqTopologyInitializer.CreateFactory(_rabbitOptions.Value);

        while (!stoppingToken.IsCancellationRequested)
        {
            IConnection? connection = null;
            IChannel? channel = null;
            try
            {
                connection = await factory.CreateConnectionAsync("orderpulse-outbox-publisher", stoppingToken);
                channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);
                await RabbitMqTopologyInitializer.EnsureTopologyAsync(channel, stoppingToken);

                while (!stoppingToken.IsCancellationRequested)
                {
                    var publishedCount = await PublishBatchAsync(channel, stoppingToken);
                    if (publishedCount < 50)
                    {
                        await _wakeupSignal.WaitForSignalOrTimeoutAsync(TimeSpan.FromMilliseconds(150), stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Outbox publisher cycle failed; retrying in 1s.");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            finally
            {
                await RabbitMqTopologyInitializer.SafeDisposeAsync(channel, connection);
            }
        }
    }

    private async Task<int> PublishBatchAsync(IChannel channel, CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        var rows = new List<OutboxRow>();
        await using (var selectCmd = new NpgsqlCommand(
            """
            SELECT id, event_type, routing_key, payload, correlation_id
            FROM outbox_messages
            WHERE published_at IS NULL AND retry_count < 10
            ORDER BY created_at ASC
            LIMIT 50
            FOR UPDATE SKIP LOCKED;
            """,
            conn,
            tx))
        {
            await using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new OutboxRow(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4)));
            }
        }

        if (rows.Count == 0)
        {
            await tx.CommitAsync(cancellationToken);
            return 0;
        }

        var now = _timeProvider.GetUtcNow();
        var publishedIds = new List<Guid>(rows.Count);

        foreach (var row in rows)
        {
            try
            {
                var props = new BasicProperties
                {
                    MessageId = row.Id.ToString("D"),
                    CorrelationId = row.CorrelationId,
                    Type = row.EventType,
                    ContentType = "application/json",
                    Persistent = true
                };

                var body = Encoding.UTF8.GetBytes(row.Payload);
                await channel.BasicPublishAsync(
                    exchange: MessagingTopology.EventsExchange,
                    routingKey: row.RoutingKey,
                    mandatory: false,
                    basicProperties: props,
                    body: body,
                    cancellationToken: cancellationToken);

                publishedIds.Add(row.Id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Failed to publish outbox message {OutboxId}.", row.Id);
                await using var failCmd = new NpgsqlCommand(
                    """
                    UPDATE outbox_messages
                    SET retry_count = retry_count + 1,
                        last_error = @err
                    WHERE id = @id;
                    """,
                    conn,
                    tx);
                failCmd.Parameters.AddWithValue("err", ex.Message);
                failCmd.Parameters.AddWithValue("id", row.Id);
                await failCmd.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        if (publishedIds.Count > 0)
        {
            await using var batchMarkCmd = new NpgsqlCommand(
                "UPDATE outbox_messages SET published_at = @now, last_error = NULL WHERE id = ANY(@ids);",
                conn,
                tx);
            batchMarkCmd.Parameters.AddWithValue("now", now);
            batchMarkCmd.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid)
            {
                Value = publishedIds.ToArray()
            });
            await batchMarkCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return rows.Count;
    }

    private sealed record OutboxRow(Guid Id, string EventType, string RoutingKey, string Payload, string CorrelationId);
}
