using OrderPulse.Api.Dtos;

namespace OrderPulse.Api.Services;

public interface IAuthService
{
    Task<UserProfileResponse> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken = default);
    Task<AuthTokensResponse> LoginAsync(LoginRequest request, CancellationToken cancellationToken = default);
    Task<AuthTokensResponse> RefreshAsync(RefreshTokenRequest request, CancellationToken cancellationToken = default);
    Task LogoutAsync(Guid userId, string? rawRefreshToken, CancellationToken cancellationToken = default);
    Task<UserProfileResponse> GetMeAsync(Guid userId, CancellationToken cancellationToken = default);
}

public interface IProductService
{
    Task<IReadOnlyList<ProductResponse>> ListProductsAsync(int limit = 50, int offset = 0, CancellationToken cancellationToken = default);
    Task<ProductResponse> GetProductAsync(Guid productId, CancellationToken cancellationToken = default);
    Task<ProductResponse> CreateProductAsync(CreateProductRequest request, CancellationToken cancellationToken = default);
    Task<ProductResponse> AdjustStockAsync(Guid productId, int delta, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ProductResponse>> ListLowStockAsync(int threshold, int limit, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ProductResponse>> BatchGetStockAsync(IReadOnlyCollection<Guid> productIds, CancellationToken cancellationToken = default);
}

public interface IOrderService
{
    Task<OrderCreationOutcome> CreateOrderAsync(
        Guid userId,
        CreateOrderRequest request,
        string? rawIdempotencyKey,
        string correlationId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OrderResponse>> ListOrdersAsync(
        Guid actorUserId,
        string actorRole,
        int limit = 50,
        int offset = 0,
        CancellationToken cancellationToken = default);

    Task<OrderResponse> GetOrderAsync(
        Guid orderId,
        Guid actorUserId,
        string actorRole,
        CancellationToken cancellationToken = default);

    Task<OrderResponse> CancelOrderAsync(
        Guid orderId,
        Guid actorUserId,
        string actorRole,
        string correlationId,
        CancellationToken cancellationToken = default);

    Task<OrderResponse> AdvanceOrderAsync(
        Guid orderId,
        string correlationId,
        CancellationToken cancellationToken = default);
}
