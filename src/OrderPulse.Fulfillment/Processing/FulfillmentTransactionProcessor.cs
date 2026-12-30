using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using OrderPulse.Fulfillment.Contracts;

namespace OrderPulse.Fulfillment.Processing;

public sealed record FulfillmentProcessOutcome(
    bool AlreadyProcessed,
    OrderStatusChangedEventDto? StatusChangedNotification,
    IReadOnlyList<StockUpdatedEventDto> StockNotifications);

public sealed class FulfillmentTransactionProcessor
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _timeProvider;

    public FulfillmentTransactionProcessor(NpgsqlDataSource dataSource, TimeProvider? timeProvider = null)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<FulfillmentProcessOutcome> ProcessAsync(
        Guid messageId,
        OrderCreatedIntegrationEvent? createdEvt,
        OrderStatusChangedIntegrationEvent? statusEvt,
        CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        var now = _timeProvider.GetUtcNow();

        if (!await TryMarkMessageProcessedAsync(conn, tx, messageId, now, cancellationToken))
        {
            await tx.RollbackAsync(cancellationToken);
            return new FulfillmentProcessOutcome(true, null, Array.Empty<StockUpdatedEventDto>());
        }

        OrderStatusChangedEventDto? statusNotification = null;
        var stockNotifications = new List<StockUpdatedEventDto>();

        if (createdEvt is { AutoFulfill: true })
        {
            statusNotification = await TryAdvanceReservedToPackedAsync(
                conn,
                tx,
                createdEvt.OrderId,
                createdEvt.CorrelationId,
                now,
                cancellationToken);
        }
        else if (statusEvt is { AutoFulfill: true } &&
                 string.Equals(statusEvt.NewStatus, OrderStatuses.Packed, StringComparison.Ordinal))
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
        return new FulfillmentProcessOutcome(false, statusNotification, stockNotifications);
    }

    private static async Task<bool> TryMarkMessageProcessedAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid messageId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO processed_messages (message_id, consumer_name, processed_at)
            VALUES (@mid, @consumer, @now)
            ON CONFLICT (message_id, consumer_name) DO NOTHING;
            """,
            conn,
            tx);
        cmd.Parameters.AddWithValue("mid", messageId);
        cmd.Parameters.AddWithValue("consumer", MessagingTopology.ConsumerName);
        cmd.Parameters.AddWithValue("now", now);

        return await cmd.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private static async Task<LockedOrderRow?> LockOrderForUpdateAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT user_id, status, auto_fulfill FROM orders WHERE id = @oid FOR UPDATE;",
            conn,
            tx);
        cmd.Parameters.AddWithValue("oid", orderId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new LockedOrderRow(reader.GetGuid(0), reader.GetString(1), reader.GetBoolean(2));
    }

    private static async Task<OrderStatusChangedEventDto?> TryAdvanceReservedToPackedAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid orderId,
        string correlationId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var order = await LockOrderForUpdateAsync(conn, tx, orderId, cancellationToken);
        if (order is null || !order.AutoFulfill || !string.Equals(order.Status, OrderStatuses.Reserved, StringComparison.Ordinal))
        {
            return null;
        }

        await UpdateOrderStatusAsync(conn, tx, orderId, OrderStatuses.Packed, now, cancellationToken);
        await InsertStatusChangedOutboxAsync(
            conn,
            tx,
            orderId,
            order.UserId,
            OrderStatuses.Reserved,
            OrderStatuses.Packed,
            true,
            correlationId,
            now,
            cancellationToken);

        return new OrderStatusChangedEventDto(orderId, order.UserId, OrderStatuses.Reserved, OrderStatuses.Packed, now);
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
        var order = await LockOrderForUpdateAsync(conn, tx, orderId, cancellationToken);
        if (order is null || !order.AutoFulfill || !string.Equals(order.Status, OrderStatuses.Packed, StringComparison.Ordinal))
        {
            return (null, stockUpdates);
        }

        var itemQuantities = await LoadOrderItemQuantitiesAsync(conn, tx, orderId, cancellationToken);
        var lockedProducts = await LockProductsInCanonicalOrderAsync(conn, tx, itemQuantities.Keys.ToArray(), cancellationToken);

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

            stockUpdates.Add(new StockUpdatedEventDto(product.Id, product.Sku, newTotal, product.Available, newReserved, now));
        }

        await using (var commitResCmd = new NpgsqlCommand(
            "UPDATE inventory_reservations SET status = @status, updated_at = @now WHERE order_id = @oid;",
            conn,
            tx))
        {
            commitResCmd.Parameters.AddWithValue("status", ReservationStatuses.Committed);
            commitResCmd.Parameters.AddWithValue("now", now);
            commitResCmd.Parameters.AddWithValue("oid", orderId);
            await commitResCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await UpdateOrderStatusAsync(conn, tx, orderId, OrderStatuses.Shipped, now, cancellationToken);
        await InsertStatusChangedOutboxAsync(
            conn,
            tx,
            orderId,
            order.UserId,
            OrderStatuses.Packed,
            OrderStatuses.Shipped,
            true,
            correlationId,
            now,
            cancellationToken);

        return (new OrderStatusChangedEventDto(orderId, order.UserId, OrderStatuses.Packed, OrderStatuses.Shipped, now), stockUpdates);
    }

    private static async Task<Dictionary<Guid, int>> LoadOrderItemQuantitiesAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        var quantities = new Dictionary<Guid, int>();
        await using var cmd = new NpgsqlCommand(
            "SELECT product_id, quantity FROM order_items WHERE order_id = @oid ORDER BY product_id ASC;",
            conn,
            tx);
        cmd.Parameters.AddWithValue("oid", orderId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            quantities[reader.GetGuid(0)] = reader.GetInt32(1);
        }

        return quantities;
    }

    private static async Task<List<LockedProductRow>> LockProductsInCanonicalOrderAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid[] productIds,
        CancellationToken cancellationToken)
    {
        var products = new List<LockedProductRow>(productIds.Length);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT id, sku, stock_total, stock_available, stock_reserved
            FROM products
            WHERE id = ANY(@pids)
            ORDER BY id ASC
            FOR UPDATE;
            """,
            conn,
            tx);
        cmd.Parameters.Add(new NpgsqlParameter("pids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = productIds });

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            products.Add(new LockedProductRow(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.GetInt32(3),
                reader.GetInt32(4)));
        }

        return products;
    }

    private static async Task UpdateOrderStatusAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid orderId,
        string newStatus,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            "UPDATE orders SET status = @status, updated_at = @now WHERE id = @oid;",
            conn,
            tx);
        cmd.Parameters.AddWithValue("status", newStatus);
        cmd.Parameters.AddWithValue("now", now);
        cmd.Parameters.AddWithValue("oid", orderId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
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

        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO outbox_messages (id, event_type, routing_key, aggregate_id, payload, correlation_id, created_at, retry_count)
            VALUES (@id, @etype, @rkey, @agg, @payload::jsonb, @corr, @now, 0);
            """,
            conn,
            tx);
        cmd.Parameters.AddWithValue("id", outboxId);
        cmd.Parameters.AddWithValue("etype", OutboxEventTypes.OrderStatusChanged);
        cmd.Parameters.AddWithValue("rkey", MessagingTopology.OrderStatusChangedRoutingKey);
        cmd.Parameters.AddWithValue("agg", orderId);
        cmd.Parameters.AddWithValue("payload", payloadJson);
        cmd.Parameters.AddWithValue("corr", evt.CorrelationId);
        cmd.Parameters.AddWithValue("now", now);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record LockedOrderRow(Guid UserId, string Status, bool AutoFulfill);

    private sealed record LockedProductRow(Guid Id, string Sku, int Total, int Available, int Reserved);
}
