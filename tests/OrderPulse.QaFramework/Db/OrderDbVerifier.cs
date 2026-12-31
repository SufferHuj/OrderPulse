using Dapper;
using FluentAssertions;
using Npgsql;
using OrderPulse.QaFramework.Polling;

namespace OrderPulse.QaFramework.Db;

public sealed record DbProductStockSnapshot(
    Guid Id,
    string Sku,
    decimal Price,
    string Currency,
    int StockTotal,
    int StockAvailable,
    int StockReserved,
    int ActiveReservationsSum);

public sealed record DbOrderSnapshot(
    Guid Id,
    Guid UserId,
    string Status,
    string Currency,
    decimal TotalAmount,
    bool AutoFulfill,
    string? IdempotencyKey,
    decimal CalculatedItemsTotal,
    int ItemsCount,
    IReadOnlyList<string> ReservationStatuses);

public sealed record DbOutboxSnapshot(
    Guid Id,
    string EventType,
    string RoutingKey,
    Guid AggregateId,
    DateTime CreatedAt,
    DateTime? PublishedAt,
    int RetryCount,
    string? LastError);

public sealed record GlobalIntegrityReport(
    int StockConservationViolations,
    int ActiveReservationMismatchCount,
    int OrderTotalMismatchCount,
    int StuckOutboxCount)
{
    public bool IsClean =>
        StockConservationViolations == 0 &&
        ActiveReservationMismatchCount == 0 &&
        OrderTotalMismatchCount == 0 &&
        StuckOutboxCount == 0;
}

public sealed class OrderDbVerifier
{
    private readonly string _connectionString;

    public OrderDbVerifier(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    public string ConnectionString => _connectionString;

    public async Task<DbProductStockSnapshot> GetProductStockAsync(Guid productId)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        const string sql = """
            SELECT
                p.id AS Id,
                p.sku AS Sku,
                p.price AS Price,
                p.currency AS Currency,
                p.stock_total AS StockTotal,
                p.stock_available AS StockAvailable,
                p.stock_reserved AS StockReserved,
                COALESCE((
                    SELECT SUM(r.quantity)::int
                    FROM inventory_reservations r
                    WHERE r.product_id = p.id AND r.status = 'Active'
                ), 0) AS ActiveReservationsSum
            FROM products p
            WHERE p.id = @ProductId;
            """;

        var row = await conn.QuerySingleOrDefaultAsync<DbProductStockSnapshot>(sql, new { ProductId = productId });
        return row ?? throw new InvalidOperationException($"Product '{productId}' not found in PostgreSQL.");
    }

    public async Task<DbOrderSnapshot> GetOrderSnapshotAsync(Guid orderId, CancellationToken ct = default)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        const string orderSql = """
            SELECT
                o.id AS Id,
                o.user_id AS UserId,
                o.status AS Status,
                o.currency AS Currency,
                o.total_amount AS TotalAmount,
                o.auto_fulfill AS AutoFulfill,
                o.idempotency_key AS IdempotencyKey,
                COALESCE((
                    SELECT SUM(oi.quantity * oi.unit_price)
                    FROM order_items oi
                    WHERE oi.order_id = o.id
                ), 0)::numeric(18,2) AS CalculatedItemsTotal,
                (SELECT COUNT(*)::int FROM order_items oi WHERE oi.order_id = o.id) AS ItemsCount
            FROM orders o
            WHERE o.id = @OrderId;
            """;

        var head = await conn.QuerySingleOrDefaultAsync(new CommandDefinition(orderSql, new { OrderId = orderId }, cancellationToken: ct));
        if (head is null)
        {
            throw new InvalidOperationException($"Order '{orderId}' not found in PostgreSQL.");
        }

        var reservationStatuses = (await conn.QueryAsync<string>(new CommandDefinition(
            "SELECT status FROM inventory_reservations WHERE order_id = @OrderId ORDER BY product_id ASC;",
            new { OrderId = orderId }, cancellationToken: ct))).ToList();

        return new DbOrderSnapshot(
            (Guid)head.id,
            (Guid)head.userid,
            (string)head.status,
            (string)head.currency,
            (decimal)head.totalamount,
            (bool)head.autofulfill,
            (string?)head.idempotencykey,
            (decimal)head.calculateditemstotal,
            (int)head.itemscount,
            reservationStatuses);
    }

    public async Task<DbProductStockSnapshot> AssertProductConservationAsync(Guid productId)
    {
        var snap = await GetProductStockAsync(productId);
        snap.StockAvailable.Should().BeGreaterThanOrEqualTo(0);
        snap.StockReserved.Should().BeGreaterThanOrEqualTo(0);
        (snap.StockAvailable + snap.StockReserved).Should().Be(
            snap.StockTotal,
            $"SKU {snap.Sku} must satisfy stock_available + stock_reserved == stock_total");
        snap.StockReserved.Should().Be(
            snap.ActiveReservationsSum,
            $"SKU {snap.Sku} stock_reserved must match SUM(Active reservations)");
        return snap;
    }

    public async Task<DbOrderSnapshot> AssertOrderTotalMatchesItemsAsync(Guid orderId)
    {
        var snap = await GetOrderSnapshotAsync(orderId);
        snap.ItemsCount.Should().BeGreaterThan(0);
        snap.TotalAmount.Should().Be(snap.CalculatedItemsTotal);
        return snap;
    }

    public async Task<int> CountOrdersByIdempotencyKeyAsync(Guid userId, string idempotencyKey)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        return await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*)::int FROM orders WHERE user_id = @UserId AND idempotency_key = @Key;",
            new { UserId = userId, Key = idempotencyKey });
    }

    public async Task<DbOutboxSnapshot> WaitForOutboxPublishedAsync(
        Guid aggregateId,
        string eventType,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        DbOutboxSnapshot? latest = null;
        return await BoundedPoller.WaitForAsync(
            async token =>
            {
                await using var conn = new NpgsqlConnection(_connectionString);
                latest = await conn.QueryFirstOrDefaultAsync<DbOutboxSnapshot>(new CommandDefinition(
                    """
                    SELECT
                        id AS Id,
                        event_type AS EventType,
                        routing_key AS RoutingKey,
                        aggregate_id AS AggregateId,
                        created_at AS CreatedAt,
                        published_at AS PublishedAt,
                        retry_count AS RetryCount,
                        last_error AS LastError
                    FROM outbox_messages
                    WHERE aggregate_id = @AggregateId AND event_type = @EventType
                    ORDER BY created_at DESC
                    LIMIT 1;
                    """,
                    new { AggregateId = aggregateId, EventType = eventType }, cancellationToken: token));

                return (latest?.PublishedAt is not null, latest);
            },
            timeout,
            TimeSpan.FromMilliseconds(25),
            () => $"Timed out after {timeout.TotalSeconds:0.##}s waiting for outbox '{eventType}' on aggregate '{aggregateId}' to be published. Last seen: {latest}",
            ct);
    }

    public Task WaitForMessageProcessedAsync(
        Guid messageId,
        TimeSpan timeout,
        string consumerName = "fulfillment-worker",
        CancellationToken ct = default)
    {
        return BoundedPoller.WaitUntilAsync(
            async token =>
            {
                await using var conn = new NpgsqlConnection(_connectionString);
                return await conn.ExecuteScalarAsync<bool>(new CommandDefinition(
                    "SELECT EXISTS (SELECT 1 FROM processed_messages WHERE message_id = @Mid AND consumer_name = @Consumer);",
                    new { Mid = messageId, Consumer = consumerName }, cancellationToken: token));
            },
            timeout,
            TimeSpan.FromMilliseconds(25),
            () => $"Timed out after {timeout.TotalSeconds:0.##}s waiting for message '{messageId}' to be recorded in processed_messages.",
            ct);
    }

    public async Task<DbOrderSnapshot> WaitForOrderStatusAsync(
        Guid orderId,
        string expectedStatus,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        string? lastStatus = null;
        return await BoundedPoller.WaitForAsync(
            async token =>
            {
                var snap = await GetOrderSnapshotAsync(orderId, token);
                lastStatus = snap.Status;
                return (string.Equals(snap.Status, expectedStatus, StringComparison.Ordinal), snap);
            },
            timeout,
            TimeSpan.FromMilliseconds(25),
            () => $"Timed out after {timeout.TotalSeconds:0.##}s waiting for order '{orderId}' to reach '{expectedStatus}' (last status: '{lastStatus}').",
            ct);
    }

    public async Task<GlobalIntegrityReport> VerifyGlobalIntegrityAsync()
    {
        await using var conn = new NpgsqlConnection(_connectionString);

        var conservationViolations = await conn.ExecuteScalarAsync<int>(
            """
            SELECT COUNT(*)::int
            FROM products
            WHERE stock_available < 0
               OR stock_reserved < 0
               OR stock_total < 0
               OR (stock_available + stock_reserved) <> stock_total;
            """);

        var reservationMismatches = await conn.ExecuteScalarAsync<int>(
            """
            SELECT COUNT(*)::int
            FROM products p
            WHERE p.stock_reserved <> COALESCE((
                SELECT SUM(r.quantity)::int
                FROM inventory_reservations r
                WHERE r.product_id = p.id AND r.status = 'Active'
            ), 0);
            """);

        var orderTotalMismatches = await conn.ExecuteScalarAsync<int>(
            """
            SELECT COUNT(*)::int
            FROM orders o
            WHERE o.total_amount <> COALESCE((
                SELECT SUM(oi.quantity * oi.unit_price)
                FROM order_items oi
                WHERE oi.order_id = o.id
            ), 0);
            """);

        var stuckOutbox = await conn.ExecuteScalarAsync<int>(
            """
            SELECT COUNT(*)::int
            FROM outbox_messages
            WHERE published_at IS NULL AND retry_count >= 5;
            """);

        return new GlobalIntegrityReport(
            conservationViolations,
            reservationMismatches,
            orderTotalMismatches,
            stuckOutbox);
    }
}
