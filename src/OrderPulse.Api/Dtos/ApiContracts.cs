namespace OrderPulse.Api.Dtos;

public sealed record RegisterRequest(string Email, string Password);

public sealed record LoginRequest(string Email, string Password);

public sealed record RefreshTokenRequest(string RefreshToken);

public sealed record LogoutRequest(string? RefreshToken);

public sealed record UserProfileResponse(
    Guid Id,
    string Email,
    string Role,
    bool IsActive,
    DateTimeOffset CreatedAt);

public sealed record AuthTokensResponse(
    string AccessToken,
    string RefreshToken,
    string TokenType,
    int ExpiresIn,
    UserProfileResponse User);

public sealed record ProductResponse(
    Guid Id,
    string Sku,
    string Name,
    decimal Price,
    string Currency,
    int StockTotal,
    int StockAvailable,
    int StockReserved,
    bool IsActive,
    DateTimeOffset UpdatedAt);

public sealed record CreateProductRequest(
    string Sku,
    string Name,
    decimal Price,
    string Currency,
    int InitialStock);

public sealed record AdjustStockRestRequest(
    int Delta,
    string? Reason);

public sealed record CreateOrderItemRequest(
    Guid ProductId,
    int Quantity);

public sealed record CreateOrderRequest(
    IReadOnlyList<CreateOrderItemRequest> Items,
    bool AutoFulfill = false);

public sealed record OrderItemResponse(
    Guid Id,
    Guid ProductId,
    string Sku,
    string Name,
    int Quantity,
    decimal UnitPrice,
    decimal LineTotal);

public sealed record OrderResponse(
    Guid Id,
    Guid UserId,
    string Status,
    string Currency,
    decimal TotalAmount,
    bool AutoFulfill,
    string? IdempotencyKey,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<OrderItemResponse> Items);

public sealed record HealthStatusResponse(
    string Status,
    string Postgres,
    string RabbitMq,
    DateTimeOffset Timestamp);
