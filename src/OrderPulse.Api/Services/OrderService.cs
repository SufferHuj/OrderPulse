using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OrderPulse.Api.Data;
using OrderPulse.Api.Data.Entities;
using OrderPulse.Api.Dtos;
using OrderPulse.Api.Errors;
using OrderPulse.Fulfillment.Contracts;
using OrderPulse.Fulfillment.Processing;
using OrderPulse.Fulfillment.Realtime;

namespace OrderPulse.Api.Services;

public sealed record OrderCreationOutcome(OrderResponse Order, bool IsIdempotentReplay);

public sealed class OrderService : IOrderService
{
    private readonly OrderPulseDbContext _db;
    private readonly IOrderRealtimeNotifier _realtimeNotifier;
    private readonly IOutboxWakeupSignal _outboxSignal;
    private readonly TimeProvider _timeProvider;

    public OrderService(
        OrderPulseDbContext db,
        IOrderRealtimeNotifier realtimeNotifier,
        IOutboxWakeupSignal outboxSignal,
        TimeProvider? timeProvider = null)
    {
        _db = db;
        _realtimeNotifier = realtimeNotifier;
        _outboxSignal = outboxSignal;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<OrderCreationOutcome> CreateOrderAsync(
        Guid userId,
        CreateOrderRequest request,
        string? rawIdempotencyKey,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        var (sortedItems, idempotencyKey, requestHash) = OrderRequestHasher.ValidateAndNormalize(request, rawIdempotencyKey);

        await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);

        if (idempotencyKey is not null)
        {
            var replay = await TryResolveIdempotentReplayAsync(userId, idempotencyKey, requestHash, cancellationToken);
            if (replay is not null)
            {
                await tx.CommitAsync(cancellationToken);
                return new OrderCreationOutcome(replay, IsIdempotentReplay: true);
            }
        }

        var productIds = sortedItems.Select(i => i.ProductId).ToArray();
        var productsById = await LockProductsInCanonicalOrderAsync(productIds, cancellationToken);

        var currency = ValidateProductsAndStockForOrder(sortedItems, productsById);

        var now = _timeProvider.GetUtcNow();
        var orderId = Guid.NewGuid();
        var totalAmount = 0m;
        var orderItems = new List<OrderItem>(sortedItems.Count);
        var reservations = new List<InventoryReservation>(sortedItems.Count);
        var stockNotifications = new List<StockUpdatedEventDto>(sortedItems.Count);
        var eventItems = new List<OrderItemEventDto>(sortedItems.Count);

        foreach (var reqItem in sortedItems)
        {
            var product = productsById[reqItem.ProductId];
            product.StockAvailable -= reqItem.Quantity;
            product.StockReserved += reqItem.Quantity;
            product.UpdatedAt = now;

            totalAmount += product.Price * reqItem.Quantity;

            orderItems.Add(new OrderItem
            {
                Id = Guid.NewGuid(),
                OrderId = orderId,
                ProductId = product.Id,
                Quantity = reqItem.Quantity,
                UnitPrice = product.Price,
                Product = product
            });

            reservations.Add(new InventoryReservation
            {
                Id = Guid.NewGuid(),
                OrderId = orderId,
                ProductId = product.Id,
                Quantity = reqItem.Quantity,
                Status = ReservationStatuses.Active,
                CreatedAt = now,
                UpdatedAt = now
            });

            stockNotifications.Add(BuildStockUpdatedEvent(product, now));
            eventItems.Add(new OrderItemEventDto(product.Id, product.Sku, product.Name, reqItem.Quantity, product.Price));
        }

        var order = new Order
        {
            Id = orderId,
            UserId = userId,
            Status = OrderStatuses.Reserved,
            Currency = currency,
            TotalAmount = totalAmount,
            AutoFulfill = request.AutoFulfill,
            IdempotencyKey = idempotencyKey,
            RequestHash = idempotencyKey is null ? null : requestHash,
            CreatedAt = now,
            UpdatedAt = now,
            Items = orderItems,
            Reservations = reservations
        };

        _db.Orders.Add(order);
        _db.OutboxMessages.Add(BuildOrderCreatedOutbox(order, eventItems, correlationId, now));

        await _db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        _outboxSignal.Signal();

        await _realtimeNotifier.NotifyOrderCreatedAsync(
            new OrderEventDto(
                order.Id,
                order.UserId,
                order.Status,
                order.Currency,
                order.TotalAmount,
                order.AutoFulfill,
                order.CreatedAt,
                order.UpdatedAt,
                eventItems),
            cancellationToken);

        await EmitStockUpdatesAsync(stockNotifications, cancellationToken);

        return new OrderCreationOutcome(MapOrder(order), IsIdempotentReplay: false);
    }

    public async Task<IReadOnlyList<OrderResponse>> ListOrdersAsync(
        Guid actorUserId,
        string actorRole,
        int limit = 50,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var clampedLimit = Math.Clamp(limit, 1, 200);
        var clampedOffset = Math.Max(0, offset);

        IQueryable<Order> query = _db.Orders
            .AsNoTracking()
            .Include(o => o.Items)
            .ThenInclude(i => i.Product);

        if (!IsOperatorOrAdmin(actorRole))
        {
            query = query.Where(o => o.UserId == actorUserId);
        }

        var orders = await query
            .OrderByDescending(o => o.CreatedAt)
            .Skip(clampedOffset)
            .Take(clampedLimit)
            .ToListAsync(cancellationToken);

        return orders.Select(MapOrder).ToList();
    }

    public async Task<OrderResponse> GetOrderAsync(
        Guid orderId,
        Guid actorUserId,
        string actorRole,
        CancellationToken cancellationToken = default)
    {
        var order = await _db.Orders
            .AsNoTracking()
            .Include(o => o.Items)
            .ThenInclude(i => i.Product)
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken)
            ?? throw DomainException.NotFound("ORDER_NOT_FOUND", $"Order '{orderId}' was not found.");

        EnsureOrderAccess(order, actorUserId, actorRole);
        return MapOrder(order);
    }

    public async Task<OrderResponse> CancelOrderAsync(
        Guid orderId,
        Guid actorUserId,
        string actorRole,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);

        var order = await LockOrderForUpdateAsync(orderId, cancellationToken);
        EnsureOrderAccess(order, actorUserId, actorRole);

        if (!string.Equals(order.Status, OrderStatuses.Reserved, StringComparison.Ordinal) &&
            !string.Equals(order.Status, OrderStatuses.Packed, StringComparison.Ordinal))
        {
            throw DomainException.Conflict("INVALID_STATE_TRANSITION", $"Cannot cancel order in status '{order.Status}'.");
        }

        var items = await LoadOrderedItemsAsync(orderId, cancellationToken);
        var productsById = await LockProductsInCanonicalOrderAsync(items.Select(i => i.ProductId).ToArray(), cancellationToken);
        var reservations = await _db.InventoryReservations.Where(r => r.OrderId == orderId).ToListAsync(cancellationToken);

        var now = _timeProvider.GetUtcNow();
        var previousStatus = order.Status;
        var stockNotifications = new List<StockUpdatedEventDto>(items.Count);

        foreach (var item in items)
        {
            var product = productsById[item.ProductId];
            product.StockReserved -= item.Quantity;
            product.StockAvailable += item.Quantity;
            product.UpdatedAt = now;
            item.Product = product;
            stockNotifications.Add(BuildStockUpdatedEvent(product, now));
        }

        foreach (var reservation in reservations)
        {
            reservation.Status = ReservationStatuses.Released;
            reservation.UpdatedAt = now;
        }

        order.Status = OrderStatuses.Cancelled;
        order.UpdatedAt = now;
        order.Items = items;

        _db.OutboxMessages.Add(BuildStatusChangedOutbox(order, previousStatus, OrderStatuses.Cancelled, correlationId, now));

        await _db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        await EmitPostCommitTransitionAsync(order, previousStatus, stockNotifications, now, cancellationToken);
        return MapOrder(order);
    }

    public async Task<OrderResponse> AdvanceOrderAsync(
        Guid orderId,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);

        var order = await LockOrderForUpdateAsync(orderId, cancellationToken);
        var items = await LoadOrderedItemsAsync(orderId, cancellationToken);
        var productIds = items.Select(i => i.ProductId).ToArray();
        var now = _timeProvider.GetUtcNow();
        var previousStatus = order.Status;
        var stockNotifications = new List<StockUpdatedEventDto>();
        IReadOnlyDictionary<Guid, Product>? productLookup = null;

        if (string.Equals(order.Status, OrderStatuses.Reserved, StringComparison.Ordinal))
        {
            productLookup = await _db.Products
                .AsNoTracking()
                .Where(p => productIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, cancellationToken);

            order.Status = OrderStatuses.Packed;
            order.UpdatedAt = now;
        }
        else if (string.Equals(order.Status, OrderStatuses.Packed, StringComparison.Ordinal))
        {
            var productsById = await LockProductsInCanonicalOrderAsync(productIds, cancellationToken);
            var reservations = await _db.InventoryReservations.Where(r => r.OrderId == orderId).ToListAsync(cancellationToken);

            foreach (var item in items)
            {
                var product = productsById[item.ProductId];
                product.StockReserved -= item.Quantity;
                product.StockTotal -= item.Quantity;
                product.UpdatedAt = now;
                stockNotifications.Add(BuildStockUpdatedEvent(product, now));
            }

            productLookup = productsById;

            foreach (var reservation in reservations)
            {
                reservation.Status = ReservationStatuses.Committed;
                reservation.UpdatedAt = now;
            }

            order.Status = OrderStatuses.Shipped;
            order.UpdatedAt = now;
        }
        else
        {
            throw DomainException.Conflict("INVALID_STATE_TRANSITION", $"Cannot advance order from terminal status '{order.Status}'.");
        }

        order.Items = items;
        _db.OutboxMessages.Add(BuildStatusChangedOutbox(order, previousStatus, order.Status, correlationId, now));

        await _db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        await EmitPostCommitTransitionAsync(order, previousStatus, stockNotifications, now, cancellationToken);
        return MapOrder(order, productLookup);
    }

    private async Task<OrderResponse?> TryResolveIdempotentReplayAsync(
        Guid userId,
        string idempotencyKey,
        string requestHash,
        CancellationToken cancellationToken)
    {
        var scopeKey = $"{userId:D}:{idempotencyKey}";
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({scopeKey}, 0))",
            cancellationToken);

        var existingOrder = await _db.Orders
            .AsNoTracking()
            .Include(o => o.Items)
            .ThenInclude(i => i.Product)
            .FirstOrDefaultAsync(o => o.UserId == userId && o.IdempotencyKey == idempotencyKey, cancellationToken);

        if (existingOrder is null)
        {
            return null;
        }

        if (!string.Equals(existingOrder.RequestHash, requestHash, StringComparison.Ordinal))
        {
            throw DomainException.Conflict(
                "IDEMPOTENCY_CONFLICT",
                "Idempotency-Key has already been used with a different request payload.");
        }

        return MapOrder(existingOrder);
    }

    private async Task<Order> LockOrderForUpdateAsync(Guid orderId, CancellationToken cancellationToken)
    {
        return await _db.Orders
            .FromSqlInterpolated($"SELECT * FROM orders WHERE id = {orderId} FOR UPDATE")
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw DomainException.NotFound("ORDER_NOT_FOUND", $"Order '{orderId}' was not found.");
    }

    private async Task<Dictionary<Guid, Product>> LockProductsInCanonicalOrderAsync(
        Guid[] productIds,
        CancellationToken cancellationToken)
    {
        var locked = await _db.Products
            .FromSqlInterpolated($"SELECT * FROM products WHERE id = ANY({productIds}) ORDER BY id ASC FOR UPDATE")
            .ToListAsync(cancellationToken);

        return locked.ToDictionary(p => p.Id);
    }

    private Task<List<OrderItem>> LoadOrderedItemsAsync(Guid orderId, CancellationToken cancellationToken) =>
        _db.OrderItems
            .Where(i => i.OrderId == orderId)
            .OrderBy(i => i.ProductId)
            .ToListAsync(cancellationToken);

    private static string ValidateProductsAndStockForOrder(
        IReadOnlyList<CreateOrderItemRequest> sortedItems,
        Dictionary<Guid, Product> productsById)
    {
        foreach (var reqItem in sortedItems)
        {
            if (!productsById.TryGetValue(reqItem.ProductId, out var product))
            {
                throw DomainException.NotFound("PRODUCT_NOT_FOUND", $"Product '{reqItem.ProductId}' was not found.");
            }

            if (!product.IsActive)
            {
                throw DomainException.Conflict("PRODUCT_INACTIVE", $"Product '{product.Sku}' is not active.");
            }
        }

        var distinctCurrencies = productsById.Values.Select(p => p.Currency).Distinct(StringComparer.Ordinal).ToList();
        if (distinctCurrencies.Count > 1)
        {
            throw DomainException.Unprocessable(
                "MIXED_CURRENCIES",
                $"Cannot mix currencies ({string.Join(", ", distinctCurrencies)}) in a single order.");
        }

        foreach (var reqItem in sortedItems)
        {
            var product = productsById[reqItem.ProductId];
            if (product.StockAvailable < reqItem.Quantity)
            {
                throw DomainException.Conflict(
                    "INSUFFICIENT_STOCK",
                    $"Insufficient stock for SKU '{product.Sku}': requested {reqItem.Quantity}, available {product.StockAvailable}.");
            }
        }

        return distinctCurrencies[0];
    }

    private async Task EmitPostCommitTransitionAsync(
        Order order,
        string previousStatus,
        IReadOnlyList<StockUpdatedEventDto> stockNotifications,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        _outboxSignal.Signal();

        await _realtimeNotifier.NotifyOrderStatusChangedAsync(
            new OrderStatusChangedEventDto(order.Id, order.UserId, previousStatus, order.Status, now),
            cancellationToken);

        await EmitStockUpdatesAsync(stockNotifications, cancellationToken);
    }

    private async Task EmitStockUpdatesAsync(
        IReadOnlyList<StockUpdatedEventDto> stockNotifications,
        CancellationToken cancellationToken)
    {
        foreach (var stockNotification in stockNotifications)
        {
            await _realtimeNotifier.NotifyStockUpdatedAsync(stockNotification, cancellationToken);
        }
    }

    private static StockUpdatedEventDto BuildStockUpdatedEvent(Product product, DateTimeOffset now) =>
        new(product.Id, product.Sku, product.StockTotal, product.StockAvailable, product.StockReserved, now);

    private static bool IsOperatorOrAdmin(string role) =>
        string.Equals(role, UserRoles.Operator, StringComparison.Ordinal) ||
        string.Equals(role, UserRoles.Admin, StringComparison.Ordinal);

    private static void EnsureOrderAccess(Order order, Guid actorUserId, string actorRole)
    {
        if (order.UserId != actorUserId && !IsOperatorOrAdmin(actorRole))
        {
            throw DomainException.Forbidden("FORBIDDEN", "You do not have permission to access this order.");
        }
    }

    private static OutboxMessage BuildOrderCreatedOutbox(
        Order order,
        IReadOnlyList<OrderItemEventDto> eventItems,
        string correlationId,
        DateTimeOffset now)
    {
        var outboxId = Guid.NewGuid();
        var effectiveCorrelationId = string.IsNullOrWhiteSpace(correlationId) ? outboxId.ToString("N") : correlationId;
        var evt = new OrderCreatedIntegrationEvent(
            outboxId,
            order.Id,
            order.UserId,
            order.Status,
            order.Currency,
            order.TotalAmount,
            order.AutoFulfill,
            effectiveCorrelationId,
            now,
            eventItems);

        return new OutboxMessage
        {
            Id = outboxId,
            EventType = OutboxEventTypes.OrderCreated,
            RoutingKey = MessagingTopology.OrderCreatedRoutingKey,
            AggregateId = order.Id,
            Payload = JsonSerializer.Serialize(evt, OrderPulseJson.SerializerOptions),
            CorrelationId = effectiveCorrelationId,
            CreatedAt = now,
            RetryCount = 0
        };
    }

    private static OutboxMessage BuildStatusChangedOutbox(
        Order order,
        string previousStatus,
        string newStatus,
        string correlationId,
        DateTimeOffset now)
    {
        var outboxId = Guid.NewGuid();
        var effectiveCorrelationId = string.IsNullOrWhiteSpace(correlationId) ? outboxId.ToString("N") : correlationId;
        var evt = new OrderStatusChangedIntegrationEvent(
            outboxId,
            order.Id,
            order.UserId,
            previousStatus,
            newStatus,
            order.AutoFulfill,
            effectiveCorrelationId,
            now);

        return new OutboxMessage
        {
            Id = outboxId,
            EventType = OutboxEventTypes.OrderStatusChanged,
            RoutingKey = MessagingTopology.OrderStatusChangedRoutingKey,
            AggregateId = order.Id,
            Payload = JsonSerializer.Serialize(evt, OrderPulseJson.SerializerOptions),
            CorrelationId = effectiveCorrelationId,
            CreatedAt = now,
            RetryCount = 0
        };
    }

    public static OrderResponse MapOrder(Order order) => MapOrder(order, productLookup: null);

    public static OrderResponse MapOrder(Order order, IReadOnlyDictionary<Guid, Product>? productLookup)
    {
        var items = order.Items
            .Select(i =>
            {
                var product = i.Product;
                if (product is null && productLookup is not null)
                {
                    productLookup.TryGetValue(i.ProductId, out product);
                }

                return (Item: i, Product: product);
            })
            .OrderBy(x => x.Product?.Sku ?? x.Item.ProductId.ToString("D"), StringComparer.Ordinal)
            .Select(x => new OrderItemResponse(
                x.Item.Id,
                x.Item.ProductId,
                x.Product?.Sku ?? string.Empty,
                x.Product?.Name ?? string.Empty,
                x.Item.Quantity,
                x.Item.UnitPrice,
                x.Item.UnitPrice * x.Item.Quantity))
            .ToList();

        return new OrderResponse(
            order.Id,
            order.UserId,
            order.Status,
            order.Currency,
            order.TotalAmount,
            order.AutoFulfill,
            order.IdempotencyKey,
            order.CreatedAt,
            order.UpdatedAt,
            items);
    }
}
