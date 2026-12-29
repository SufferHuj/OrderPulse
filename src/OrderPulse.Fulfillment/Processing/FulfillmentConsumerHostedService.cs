using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using OrderPulse.Fulfillment.Contracts;
using OrderPulse.Fulfillment.Messaging;
using OrderPulse.Fulfillment.Options;
using OrderPulse.Fulfillment.Realtime;
using OrderPulse.Fulfillment.Webhooks;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace OrderPulse.Fulfillment.Processing;

public sealed record FulfillmentDataSource(string ConnectionString);

public sealed class FulfillmentConsumerHostedService : BackgroundService
{
    private readonly FulfillmentDataSource _dataSource;
    private readonly IOptions<RabbitMqOptions> _rabbitOptions;
    private readonly IOptionsMonitor<FulfillmentOptions> _fulfillmentOptions;
    private readonly IOrderRealtimeNotifier _realtimeNotifier;
    private readonly IWebhookDispatcher _webhookDispatcher;
    private readonly IOutboxWakeupSignal _outboxSignal;
    private readonly ILogger<FulfillmentConsumerHostedService> _logger;

    public FulfillmentConsumerHostedService(
        FulfillmentDataSource dataSource,
        IOptions<RabbitMqOptions> rabbitOptions,
        IOptionsMonitor<FulfillmentOptions> fulfillmentOptions,
        IOrderRealtimeNotifier realtimeNotifier,
        IWebhookDispatcher webhookDispatcher,
        IOutboxWakeupSignal outboxSignal,
        ILogger<FulfillmentConsumerHostedService> logger)
    {
        _dataSource = dataSource;
        _rabbitOptions = rabbitOptions;
        _fulfillmentOptions = fulfillmentOptions;
        _realtimeNotifier = realtimeNotifier;
        _webhookDispatcher = webhookDispatcher;
        _outboxSignal = outboxSignal;
        _logger = logger;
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
                connection = await factory.CreateConnectionAsync("orderpulse-fulfillment-consumer", stoppingToken);
                channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);
                await RabbitMqTopologyInitializer.EnsureTopologyAsync(channel, stoppingToken);
                await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 10, global: false, cancellationToken: stoppingToken);

                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += async (_, ea) =>
                {
                    await HandleDeliveryAsync(channel, ea, stoppingToken);
                };

                await channel.BasicConsumeAsync(
                    queue: MessagingTopology.FulfillmentQueue,
                    autoAck: false,
                    consumer: consumer,
                    cancellationToken: stoppingToken);

                _logger.LogInformation("Fulfillment consumer started on queue {Queue}.", MessagingTopology.FulfillmentQueue);
                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Fulfillment consumer disconnected; retrying in 1.5s.");
                await SafeDelayAsync(TimeSpan.FromMilliseconds(1500), stoppingToken);
            }
            finally
            {
                if (channel is not null)
                {
                    try
                    {
                        await channel.CloseAsync(CancellationToken.None);
                    }
                    catch
                    {
                        // Ignore cleanup errors during shutdown.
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
                        // Ignore cleanup errors during shutdown.
                    }

                    await connection.DisposeAsync();
                }
            }
        }
    }

    private async Task HandleDeliveryAsync(IChannel channel, BasicDeliverEventArgs ea, CancellationToken cancellationToken)
    {
        var rawBody = Encoding.UTF8.GetString(ea.Body.Span);
        var messageIdHeader = ea.BasicProperties.MessageId;
        var routingKey = ea.RoutingKey;

        if (!Guid.TryParse(messageIdHeader, out var messageId))
        {
            _logger.LogWarning("Rejecting message without valid UUID MessageId ({MessageId}) to DLQ.", messageIdHeader);
            await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: false, cancellationToken);
            return;
        }

        OrderCreatedIntegrationEvent? createdEvt = null;
        OrderStatusChangedIntegrationEvent? statusEvt = null;

        try
        {
            if (string.Equals(routingKey, MessagingTopology.OrderCreatedRoutingKey, StringComparison.Ordinal))
            {
                createdEvt = JsonSerializer.Deserialize<OrderCreatedIntegrationEvent>(rawBody, OrderPulseJson.SerializerOptions);
                if (createdEvt is null || createdEvt.OrderId == Guid.Empty)
                {
                    throw new JsonException("Invalid OrderCreated payload.");
                }
            }
            else if (string.Equals(routingKey, MessagingTopology.OrderStatusChangedRoutingKey, StringComparison.Ordinal))
            {
                statusEvt = JsonSerializer.Deserialize<OrderStatusChangedIntegrationEvent>(rawBody, OrderPulseJson.SerializerOptions);
                if (statusEvt is null || statusEvt.OrderId == Guid.Empty || string.IsNullOrWhiteSpace(statusEvt.NewStatus))
                {
                    throw new JsonException("Invalid OrderStatusChanged payload.");
                }
            }
            else
            {
                throw new JsonException($"Unsupported routing key '{routingKey}'.");
            }
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Poison message {MessageId} on {RoutingKey}; routing to DLQ.", messageId, routingKey);
            await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: false, cancellationToken);
            return;
        }

        var stepDelayMs = _fulfillmentOptions.CurrentValue.StepDelayMs;
        if (stepDelayMs > 0)
        {
            await Task.Delay(stepDelayMs, cancellationToken);
        }

        try
        {
            var result = await ProcessTransactionalAsync(messageId, createdEvt, statusEvt, cancellationToken);
            if (!result.AlreadyProcessed)
            {
                if (result.StatusChangedNotification is not null)
                {
                    _outboxSignal.Signal();
                    await _realtimeNotifier.NotifyOrderStatusChangedAsync(result.StatusChangedNotification, cancellationToken);
                }

                foreach (var stockNotification in result.StockNotifications)
                {
                    await _realtimeNotifier.NotifyStockUpdatedAsync(stockNotification, cancellationToken);
                }

                await _webhookDispatcher.DispatchAsync(routingKey, messageId, rawBody, cancellationToken);
            }

            await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Host is stopping; allow broker to redeliver unacked message.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Transient error processing message {MessageId}; requeueing.", messageId);
            await SafeDelayAsync(TimeSpan.FromMilliseconds(200), cancellationToken);
            await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: true, cancellationToken);
        }
    }

    private async Task<ProcessOutcome> ProcessTransactionalAsync(
        Guid messageId,
        OrderCreatedIntegrationEvent? createdEvt,
        OrderStatusChangedIntegrationEvent? statusEvt,
        CancellationToken cancellationToken)
    {
        await using var conn = new NpgsqlConnection(_dataSource.ConnectionString);
        await conn.OpenAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        var now = DateTimeOffset.UtcNow;

        await using (var dedupCmd = new NpgsqlCommand(
            """
            INSERT INTO processed_messages (message_id, consumer_name, processed_at)
            VALUES (@mid, @consumer, @now)
            ON CONFLICT (message_id, consumer_name) DO NOTHING;
            """,
            conn,
            tx))
        {
            dedupCmd.Parameters.AddWithValue("mid", messageId);
            dedupCmd.Parameters.AddWithValue("consumer", MessagingTopology.ConsumerName);
            dedupCmd.Parameters.AddWithValue("now", now);

            var inserted = await dedupCmd.ExecuteNonQueryAsync(cancellationToken);
            if (inserted == 0)
            {
                await tx.RollbackAsync(cancellationToken);
                return new ProcessOutcome(true, null, Array.Empty<StockUpdatedEventDto>());
            }
        }

        OrderStatusChangedEventDto? statusNotification = null;
        var stockNotifications = new List<StockUpdatedEventDto>();

        if (createdEvt is not null && createdEvt.AutoFulfill)
        {
            statusNotification = await TryAdvanceReservedToPackedAsync(
                conn,
                tx,
                createdEvt.OrderId,
                createdEvt.CorrelationId,
                now,
                cancellationToken);
        }
        else if (statusEvt is not null &&
                 statusEvt.AutoFulfill &&
                 string.Equals(statusEvt.NewStatus, "Packed", StringComparison.Ordinal))
        {
            (statusNotification, stockNotifications) = await TryAdvancePackedToShippedAsync(
                conn,
                tx,
                statusEvt.OrderId,
                statusEvt.CorrelationId,
                now,
                cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return new ProcessOutcome(false, statusNotification, stockNotifications);
    }

    private static async Task<OrderStatusChangedEventDto?> TryAdvanceReservedToPackedAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid orderId,
        string correlationId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        Guid userId;
        string currentStatus;
        bool autoFulfill;

        await using (var lockOrderCmd = new NpgsqlCommand(
            "SELECT user_id, status, auto_fulfill FROM orders WHERE id = @oid FOR UPDATE;",
            conn,
            tx))
        {
            lockOrderCmd.Parameters.AddWithValue("oid", orderId);
            await using var reader = await lockOrderCmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            userId = reader.GetGuid(0);
            currentStatus = reader.GetString(1);
            autoFulfill = reader.GetBoolean(2);
        }

        if (!autoFulfill || !string.Equals(currentStatus, "Reserved", StringComparison.Ordinal))
        {
            return null;
        }

        await using (var updateCmd = new NpgsqlCommand(
            "UPDATE orders SET status = 'Packed', updated_at = @now WHERE id = @oid;",
            conn,
            tx))
        {
            updateCmd.Parameters.AddWithValue("now", now);
            updateCmd.Parameters.AddWithValue("oid", orderId);
            await updateCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertStatusChangedOutboxAsync(
            conn,
            tx,
            orderId,
            userId,
            previousStatus: "Reserved",
            newStatus: "Packed",
            autoFulfill: true,
            correlationId: correlationId,
            now: now,
            cancellationToken: cancellationToken);

        return new OrderStatusChangedEventDto(orderId, userId, "Reserved", "Packed", now);
    }

    private static async Task<(OrderStatusChangedEventDto? StatusEvt, List<StockUpdatedEventDto> StockEvts)> TryAdvancePackedToShippedAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid orderId,
        string correlationId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var stockUpdates = new List<StockUpdatedEventDto>();
        Guid userId;
        string currentStatus;
        bool autoFulfill;

        await using (var lockOrderCmd = new NpgsqlCommand(
            "SELECT user_id, status, auto_fulfill FROM orders WHERE id = @oid FOR UPDATE;",
            conn,
            tx))
        {
            lockOrderCmd.Parameters.AddWithValue("oid", orderId);
            await using var reader = await lockOrderCmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return (null, stockUpdates);
            }

            userId = reader.GetGuid(0);
            currentStatus = reader.GetString(1);
            autoFulfill = reader.GetBoolean(2);
        }

        if (!autoFulfill || !string.Equals(currentStatus, "Packed", StringComparison.Ordinal))
        {
            return (null, stockUpdates);
        }

        var itemQuantities = new Dictionary<Guid, int>();
        await using (var itemsCmd = new NpgsqlCommand(
            "SELECT product_id, quantity FROM order_items WHERE order_id = @oid ORDER BY product_id ASC;",
            conn,
            tx))
        {
            itemsCmd.Parameters.AddWithValue("oid", orderId);
            await using var reader = await itemsCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                itemQuantities[reader.GetGuid(0)] = reader.GetInt32(1);
            }
        }

        var productIds = itemQuantities.Keys.ToArray();
        var lockedProducts = new List<(Guid Id, string Sku, int Total, int Available, int Reserved)>();

        await using (var lockProductsCmd = new NpgsqlCommand(
            """
            SELECT id, sku, stock_total, stock_available, stock_reserved
            FROM products
            WHERE id = ANY(@pids)
            ORDER BY id ASC
            FOR UPDATE;
            """,
            conn,
            tx))
        {
            lockProductsCmd.Parameters.Add(new NpgsqlParameter("pids", NpgsqlDbType.Array | NpgsqlDbType.Uuid)
            {
                Value = productIds
            });

            await using var reader = await lockProductsCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                lockedProducts.Add((
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetInt32(2),
                    reader.GetInt32(3),
                    reader.GetInt32(4)));
            }
        }

        foreach (var product in lockedProducts)
        {
            var qty = itemQuantities[product.Id];
            var newReserved = product.Reserved - qty;
            var newTotal = product.Total - qty;

            await using var updateProductCmd = new NpgsqlCommand(
                """
                UPDATE products
                SET stock_reserved = @reserved,
                    stock_total = @total,
                    updated_at = @now
                WHERE id = @pid;
                """,
                conn,
                tx);
            updateProductCmd.Parameters.AddWithValue("reserved", newReserved);
            updateProductCmd.Parameters.AddWithValue("total", newTotal);
            updateProductCmd.Parameters.AddWithValue("now", now);
            updateProductCmd.Parameters.AddWithValue("pid", product.Id);
            await updateProductCmd.ExecuteNonQueryAsync(cancellationToken);

            stockUpdates.Add(new StockUpdatedEventDto(
                product.Id,
                product.Sku,
                newTotal,
                product.Available,
                newReserved,
                now));
        }

        await using (var commitResCmd = new NpgsqlCommand(
            "UPDATE inventory_reservations SET status = 'Committed', updated_at = @now WHERE order_id = @oid;",
            conn,
            tx))
        {
            commitResCmd.Parameters.AddWithValue("now", now);
            commitResCmd.Parameters.AddWithValue("oid", orderId);
            await commitResCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var shipOrderCmd = new NpgsqlCommand(
            "UPDATE orders SET status = 'Shipped', updated_at = @now WHERE id = @oid;",
            conn,
            tx))
        {
            shipOrderCmd.Parameters.AddWithValue("now", now);
            shipOrderCmd.Parameters.AddWithValue("oid", orderId);
            await shipOrderCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await InsertStatusChangedOutboxAsync(
            conn,
            tx,
            orderId,
            userId,
            previousStatus: "Packed",
            newStatus: "Shipped",
            autoFulfill: true,
            correlationId: correlationId,
            now: now,
            cancellationToken: cancellationToken);

        return (new OrderStatusChangedEventDto(orderId, userId, "Packed", "Shipped", now), stockUpdates);
    }

    private static async Task InsertStatusChangedOutboxAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid orderId,
        Guid userId,
        string previousStatus,
        string newStatus,
        bool autoFulfill,
        string correlationId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var outboxId = Guid.NewGuid();
        var evt = new OrderStatusChangedIntegrationEvent(
            outboxId,
            orderId,
            userId,
            previousStatus,
            newStatus,
            autoFulfill,
            string.IsNullOrWhiteSpace(correlationId) ? outboxId.ToString("N") : correlationId,
            now);

        var payloadJson = JsonSerializer.Serialize(evt, OrderPulseJson.SerializerOptions);

        await using var outboxCmd = new NpgsqlCommand(
            """
            INSERT INTO outbox_messages (id, event_type, routing_key, aggregate_id, payload, correlation_id, created_at, retry_count)
            VALUES (@id, @etype, @rkey, @agg, @payload::jsonb, @corr, @now, 0);
            """,
            conn,
            tx);

        outboxCmd.Parameters.AddWithValue("id", outboxId);
        outboxCmd.Parameters.AddWithValue("etype", "OrderStatusChanged");
        outboxCmd.Parameters.AddWithValue("rkey", MessagingTopology.OrderStatusChangedRoutingKey);
        outboxCmd.Parameters.AddWithValue("agg", orderId);
        outboxCmd.Parameters.AddWithValue("payload", payloadJson);
        outboxCmd.Parameters.AddWithValue("corr", evt.CorrelationId);
        outboxCmd.Parameters.AddWithValue("now", now);
        await outboxCmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task SafeDelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation during backoff.
        }
    }

    private sealed record ProcessOutcome(
        bool AlreadyProcessed,
        OrderStatusChangedEventDto? StatusChangedNotification,
        IReadOnlyList<StockUpdatedEventDto> StockNotifications);
}
