using System.Security.Cryptography;
using System.Text;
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

public sealed class OrderService
{
    private readonly OrderPulseDbContext _db;
    private readonly IOrderRealtimeNotifier _realtimeNotifier;
    private readonly IOutboxWakeupSignal _outboxSignal;

    public OrderService(
        OrderPulseDbContext db,
        IOrderRealtimeNotifier realtimeNotifier,
        IOutboxWakeupSignal outboxSignal)
    {
        _db = db;
        _realtimeNotifier = realtimeNotifier;
        _outboxSignal = outboxSignal;
    }

    public async Task<OrderCreationOutcome> CreateOrderAsync(
        Guid userId,
        CreateOrderRequest request,
        string? rawIdempotencyKey,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        if (request.Items is null || request.Items.Count == 0)
        {
            throw DomainException.Unprocessable("VALIDATION_ERROR", "Order must contain at least one item.");
        }

        if (request.Items.Count > 50)
        {
            throw DomainException.Unprocessable("VALIDATION_ERROR", "Order cannot contain more than 50 distinct items.");
        }

        var seenProducts = new HashSet<Guid>();
        foreach (var item in request.Items)
        {
            if (item.ProductId == Guid.Empty)
            {
                throw DomainException.Unprocessable("VALIDATION_ERROR", "Item product_id must be a valid non-empty UUID.");
            }

            if (item.Quantity <= 0)
            {
                throw DomainException.Unprocessable("VALIDATION_ERROR", "Item quantity must be strictly positive.");
            }

            if (!seenProducts.Add(item.ProductId))
            {
                throw DomainException.Unprocessable("DUPLICATE_ORDER_ITEMS", $"Duplicate product_id '{item.ProductId}' in order items.");
            }
        }

        var idempotencyKey = string.IsNullOrWhiteSpace(rawIdempotencyKey) ? null : rawIdempotencyKey.Trim();
        if (idempotencyKey is not null && idempotencyKey.Length > 128)
        {
            throw DomainException.Unprocessable("VALIDATION_ERROR", "Idempotency-Key must not exceed 128 characters.");
        }

        var sortedItems = request.Items
            .OrderBy(i => i.ProductId.ToString("D"), StringComparer.OrdinalIgnoreCase)
            .ToList();

        var requestHash = ComputeCanonicalRequestHash(sortedItems, request.AutoFulfill);

        await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);

        if (idempotencyKey is not null)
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

            if (existingOrder is not null)
            {
                if (!string.Equals(existingOrder.RequestHash, requestHash, StringComparison.Ordinal))
                {
                    await tx.RollbackAsync(cancellationToken);
                    throw DomainException.Conflict(
                        "IDEMPOTENCY_CONFLICT",
                        "Idempotency-Key has already been used with a different request payload.");
                }

                await tx.CommitAsync(cancellationToken);
                return new OrderCreationOutcome(MapOrder(existingOrder), IsIdempotentReplay: true);
            }
        }

        var productIds = sortedItems.Select(i => i.ProductId).ToArray();
        var lockedProducts = await _db.Products
            .FromSqlInterpolated($"SELECT * FROM products WHERE id = ANY({productIds}) ORDER BY id ASC FOR UPDATE")
            .ToListAsync(cancellationToken);

        var productsById = lockedProducts.ToDictionary(p => p.Id);
        foreach (var reqItem in sortedItems)
        {
            if (!productsById.TryGetValue(reqItem.ProductId, out var product))
            {
                await tx.RollbackAsync(cancellationToken);
                throw DomainException.NotFound("PRODUCT_NOT_FOUND", $"Product '{reqItem.ProductId}' was not found.");
            }

            if (!product.IsActive)
            {
                await tx.RollbackAsync(cancellationToken);
                throw DomainException.Conflict("PRODUCT_INACTIVE", $"Product '{product.Sku}' is not active.");
            }
        }

        var distinctCurrencies = lockedProducts.Select(p => p.Currency).Distinct(StringComparer.Ordinal).ToList();
        if (distinctCurrencies.Count > 1)
        {
            await tx.RollbackAsync(cancellationToken);
            throw DomainException.Unprocessable(
                "MIXED_CURRENCIES",
                $"Cannot mix currencies ({string.Join(", ", distinctCurrencies)}) in a single order.");
        }

        foreach (var reqItem in sortedItems)
        {
            var product = productsById[reqItem.ProductId];
            if (product.StockAvailable < reqItem.Quantity)
            {
                await tx.RollbackAsync(cancellationToken);
                throw DomainException.Conflict(
                    "INSUFFICIENT_STOCK",
                    $"Insufficient stock for SKU '{product.Sku}': requested {reqItem.Quantity}, available {product.StockAvailable}.");
            }
        }

        var now = DateTimeOffset.UtcNow;
        var orderId = Guid.NewGuid();
        var currency = distinctCurrencies[0];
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

            var lineTotal = product.Price * reqItem.Quantity;
            totalAmount += lineTotal;

            var orderItem = new OrderItem
            {
                Id = Guid.NewGuid(),
                OrderId = orderId,
                ProductId = product.Id,
                Quantity = reqItem.Quantity,
                UnitPrice = product.Price,
                Product = product
            };
            orderItems.Add(orderItem);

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

            stockNotifications.Add(new StockUpdatedEventDto(
                product.Id,
                product.Sku,
                product.StockTotal,
                product.StockAvailable,
                product.StockReserved,
                now));

            eventItems.Add(new OrderItemEventDto(
                product.Id,
                product.Sku,
                product.Name,
                reqItem.Quantity,
                product.Price));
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

        var outboxId = Guid.NewGuid();
        var effectiveCorrelationId = string.IsNullOrWhiteSpace(correlationId) ? outboxId.ToString("N") : correlationId;
        var createdIntegrationEvt = new OrderCreatedIntegrationEvent(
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

        var outbox = new OutboxMessage
        {
            Id = outboxId,
            EventType = "OrderCreated",
            RoutingKey = MessagingTopology.OrderCreatedRoutingKey,
            AggregateId = order.Id,
            Payload = JsonSerializer.Serialize(createdIntegrationEvt, OrderPulseJson.SerializerOptions),
            CorrelationId = effectiveCorrelationId,
            CreatedAt = now,
            RetryCount = 0
        };

        _db.Orders.Add(order);
        _db.OutboxMessages.Add(outbox);

        await _db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        _outboxSignal.Signal();

        var orderCreatedRealtime = new OrderEventDto(
            order.Id,
            order.UserId,
            order.Status,
            order.Currency,
            order.TotalAmount,
            order.AutoFulfill,
            order.CreatedAt,
            order.UpdatedAt,
            eventItems);

        await _realtimeNotifier.NotifyOrderCreatedAsync(orderCreatedRealtime, cancellationToken);
        foreach (var stockNotification in stockNotifications)
        {
            await _realtimeNotifier.NotifyStockUpdatedAsync(stockNotification, cancellationToken);
        }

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

        var isPrivileged = string.Equals(actorRole, UserRoles.Operator, StringComparison.Ordinal) ||
                           string.Equals(actorRole, UserRoles.Admin, StringComparison.Ordinal);

        if (!isPrivileged)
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

        var order = await _db.Orders
            .FromSqlInterpolated($"SELECT * FROM orders WHERE id = {orderId} FOR UPDATE")
            .FirstOrDefaultAsync(cancellationToken);

        if (order is null)
        {
            await tx.RollbackAsync(cancellationToken);
            throw DomainException.NotFound("ORDER_NOT_FOUND", $"Order '{orderId}' was not found.");
        }

        EnsureOrderAccess(order, actorUserId, actorRole);

        if (!string.Equals(order.Status, OrderStatuses.Reserved, StringComparison.Ordinal) &&
            !string.Equals(order.Status, OrderStatuses.Packed, StringComparison.Ordinal))
        {
            await tx.RollbackAsync(cancellationToken);
            throw DomainException.Conflict(
                "INVALID_STATE_TRANSITION",
                $"Cannot cancel order in status '{order.Status}'.");
        }

        var items = await _db.OrderItems
            .Where(i => i.OrderId == orderId)
            .OrderBy(i => i.ProductId)
            .ToListAsync(cancellationToken);

        var productIds = items.Select(i => i.ProductId).ToArray();
        var lockedProducts = await _db.Products
            .FromSqlInterpolated($"SELECT * FROM products WHERE id = ANY({productIds}) ORDER BY id ASC FOR UPDATE")
            .ToListAsync(cancellationToken);

        var reservations = await _db.InventoryReservations
            .Where(r => r.OrderId == orderId)
            .ToListAsync(cancellationToken);

        var now = DateTimeOffset.UtcNow;
        var previousStatus = order.Status;
        var productsById = lockedProducts.ToDictionary(p => p.Id);
        var stockNotifications = new List<StockUpdatedEventDto>(items.Count);

        foreach (var item in items)
        {
            var product = productsById[item.ProductId];
            product.StockReserved -= item.Quantity;
            product.StockAvailable += item.Quantity;
            product.UpdatedAt = now;
            item.Product = product;

            stockNotifications.Add(new StockUpdatedEventDto(
                product.Id,
                product.Sku,
                product.StockTotal,
                product.StockAvailable,
                product.StockReserved,
                now));
        }

        foreach (var reservation in reservations)
        {
            reservation.Status = ReservationStatuses.Released;
            reservation.UpdatedAt = now;
        }

        order.Status = OrderStatuses.Cancelled;
        order.UpdatedAt = now;
        order.Items = items;

        var outbox = CreateStatusChangedOutbox(order, previousStatus, OrderStatuses.Cancelled, correlationId, now);
        _db.OutboxMessages.Add(outbox);

        await _db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        _outboxSignal.Signal();

        await _realtimeNotifier.NotifyOrderStatusChangedAsync(
            new OrderStatusChangedEventDto(order.Id, order.UserId, previousStatus, OrderStatuses.Cancelled, now),
            cancellationToken);

        foreach (var stockNotification in stockNotifications)
        {
            await _realtimeNotifier.NotifyStockUpdatedAsync(stockNotification, cancellationToken);
        }

        return MapOrder(order);
    }

    public async Task<OrderResponse> AdvanceOrderAsync(
        Guid orderId,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);

        var order = await _db.Orders
            .FromSqlInterpolated($"SELECT * FROM orders WHERE id = {orderId} FOR UPDATE")
            .FirstOrDefaultAsync(cancellationToken);

        if (order is null)
        {
            await tx.RollbackAsync(cancellationToken);
            throw DomainException.NotFound("ORDER_NOT_FOUND", $"Order '{orderId}' was not found.");
        }

        var items = await _db.OrderItems
            .Where(i => i.OrderId == orderId)
            .OrderBy(i => i.ProductId)
            .ToListAsync(cancellationToken);

        var productIds = items.Select(i => i.ProductId).ToArray();
        var now = DateTimeOffset.UtcNow;
        var previousStatus = order.Status;
        var stockNotifications = new List<StockUpdatedEventDto>();

        if (string.Equals(order.Status, OrderStatuses.Reserved, StringComparison.Ordinal))
        {
            var products = await _db.Products
                .AsNoTracking()
                .Where(p => productIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, cancellationToken);

            foreach (var item in items)
            {
                item.Product = products[item.ProductId];
            }

            order.Status = OrderStatuses.Packed;
            order.UpdatedAt = now;
        }
        else if (string.Equals(order.Status, OrderStatuses.Packed, StringComparison.Ordinal))
        {
            var lockedProducts = await _db.Products
                .FromSqlInterpolated($"SELECT * FROM products WHERE id = ANY({productIds}) ORDER BY id ASC FOR UPDATE")
                .ToListAsync(cancellationToken);

            var reservations = await _db.InventoryReservations
                .Where(r => r.OrderId == orderId)
                .ToListAsync(cancellationToken);

            var productsById = lockedProducts.ToDictionary(p => p.Id);
            foreach (var item in items)
            {
                var product = productsById[item.ProductId];
                product.StockReserved -= item.Quantity;
                product.StockTotal -= item.Quantity;
                product.UpdatedAt = now;
                item.Product = product;

                stockNotifications.Add(new StockUpdatedEventDto(
                    product.Id,
                    product.Sku,
                    product.StockTotal,
                    product.StockAvailable,
                    product.StockReserved,
                    now));
            }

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
            await tx.RollbackAsync(cancellationToken);
            throw DomainException.Conflict(
                "INVALID_STATE_TRANSITION",
                $"Cannot advance order from terminal status '{order.Status}'.");
        }

        order.Items = items;
        var outbox = CreateStatusChangedOutbox(order, previousStatus, order.Status, correlationId, now);
        _db.OutboxMessages.Add(outbox);

        await _db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        _outboxSignal.Signal();

        await _realtimeNotifier.NotifyOrderStatusChangedAsync(
            new OrderStatusChangedEventDto(order.Id, order.UserId, previousStatus, order.Status, now),
            cancellationToken);

        foreach (var stockNotification in stockNotifications)
        {
            await _realtimeNotifier.NotifyStockUpdatedAsync(stockNotification, cancellationToken);
        }

        return MapOrder(order);
    }

    private static void EnsureOrderAccess(Order order, Guid actorUserId, string actorRole)
    {
        if (order.UserId == actorUserId)
        {
            return;
        }

        if (string.Equals(actorRole, UserRoles.Operator, StringComparison.Ordinal) ||
            string.Equals(actorRole, UserRoles.Admin, StringComparison.Ordinal))
        {
            return;
        }

        throw DomainException.Forbidden("FORBIDDEN", "You do not have permission to access this order.");
    }

    private static OutboxMessage CreateStatusChangedOutbox(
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
            EventType = "OrderStatusChanged",
            RoutingKey = MessagingTopology.OrderStatusChangedRoutingKey,
            AggregateId = order.Id,
            Payload = JsonSerializer.Serialize(evt, OrderPulseJson.SerializerOptions),
            CorrelationId = effectiveCorrelationId,
            CreatedAt = now,
            RetryCount = 0
        };
    }

    private static string ComputeCanonicalRequestHash(IReadOnlyList<CreateOrderItemRequest> sortedItems, bool autoFulfill)
    {
        var sb = new StringBuilder();
        sb.Append("auto_fulfill=").Append(autoFulfill ? '1' : '0');
        foreach (var item in sortedItems)
        {
            sb.Append('|').Append(item.ProductId.ToString("D")).Append(':').Append(item.Quantity);
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static OrderResponse MapOrder(Order order)
    {
        var items = order.Items
            .OrderBy(i => i.Product?.Sku ?? i.ProductId.ToString("D"), StringComparer.Ordinal)
            .Select(i => new OrderItemResponse(
                i.Id,
                i.ProductId,
                i.Product?.Sku ?? string.Empty,
                i.Product?.Name ?? string.Empty,
                i.Quantity,
                i.UnitPrice,
                i.UnitPrice * i.Quantity))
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
