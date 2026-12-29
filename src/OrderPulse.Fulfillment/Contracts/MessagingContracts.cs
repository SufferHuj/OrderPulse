using System.Text.Json;

namespace OrderPulse.Fulfillment.Contracts;

public static class MessagingTopology
{
    public const string EventsExchange = "orderpulse.events";
    public const string DeadLetterExchange = "orderpulse.dlx";
    public const string FulfillmentQueue = "orderpulse.fulfillment.queue";
    public const string FulfillmentDlq = "orderpulse.fulfillment.dlq";
    public const string DeadLetterRoutingKey = "fulfillment.dead";
    public const string OrderBindingPattern = "order.*";
    public const string OrderCreatedRoutingKey = "order.created";
    public const string OrderStatusChangedRoutingKey = "order.status_changed";
    public const string ConsumerName = "fulfillment-worker";
}

public static class OrderPulseJson
{
    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };
}

public sealed record OrderItemEventDto(
    Guid ProductId,
    string Sku,
    string Name,
    int Quantity,
    decimal UnitPrice);

public sealed record OrderCreatedIntegrationEvent(
    Guid EventId,
    Guid OrderId,
    Guid UserId,
    string Status,
    string Currency,
    decimal TotalAmount,
    bool AutoFulfill,
    string CorrelationId,
    DateTimeOffset OccurredAt,
    IReadOnlyList<OrderItemEventDto> Items);

public sealed record OrderStatusChangedIntegrationEvent(
    Guid EventId,
    Guid OrderId,
    Guid UserId,
    string PreviousStatus,
    string NewStatus,
    bool AutoFulfill,
    string CorrelationId,
    DateTimeOffset OccurredAt);

public sealed record OrderEventDto(
    Guid OrderId,
    Guid UserId,
    string Status,
    string Currency,
    decimal TotalAmount,
    bool AutoFulfill,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<OrderItemEventDto> Items);

public sealed record OrderStatusChangedEventDto(
    Guid OrderId,
    Guid UserId,
    string PreviousStatus,
    string NewStatus,
    DateTimeOffset UpdatedAt);

public sealed record StockUpdatedEventDto(
    Guid ProductId,
    string Sku,
    int StockTotal,
    int StockAvailable,
    int StockReserved,
    DateTimeOffset UpdatedAt);

public sealed record InternalRealtimeNotificationRequest(
    string NotificationType,
    OrderEventDto? OrderCreated,
    OrderStatusChangedEventDto? OrderStatusChanged,
    StockUpdatedEventDto? StockUpdated);
