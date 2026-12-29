using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentValidation;
using OrderPulse.QaFramework.Contracts;
using OrderPulse.QaFramework.Http;
using OrderPulse.QaFramework.Security;

namespace OrderPulse.QaFramework.Api;

public sealed class OrderPulseApiClient
{
    private static readonly QaUserProfileValidator UserValidator = new();
    private static readonly QaAuthTokensValidator AuthTokensValidator = new();
    private static readonly QaProductValidator ProductValidator = new();
    private static readonly QaOrderValidator OrderValidator = new();
    private static readonly QaHealthStatusValidator HealthValidator = new();
    private static readonly QaProblemDetailsValidator ProblemValidator = new();
    private static readonly HttpStatusCode[] OkOnly = { HttpStatusCode.OK };
    private static readonly HttpStatusCode[] CreatedOnly = { HttpStatusCode.Created };
    private static readonly HttpStatusCode[] NoContentOnly = { HttpStatusCode.NoContent };
    private static readonly HttpStatusCode[] CreatedOrOk = { HttpStatusCode.Created, HttpStatusCode.OK };

    private readonly ResilientHttpRequester _requester;
    private readonly string? _bearerToken;

    public OrderPulseApiClient(ResilientHttpRequester requester, string? bearerToken = null)
    {
        _requester = requester ?? throw new ArgumentNullException(nameof(requester));
        _bearerToken = bearerToken;
        if (!string.IsNullOrWhiteSpace(bearerToken))
        {
            _requester.Masker.RegisterSecret(bearerToken);
        }
    }

    public SecretMasker Masker => _requester.Masker;

    public OrderPulseApiClient WithToken(string accessToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        _requester.Masker.RegisterSecret(accessToken);
        return new OrderPulseApiClient(_requester, accessToken);
    }

    public OrderPulseApiClient WithoutToken() => new(_requester, null);

    public async Task<QaHealthStatus> GetHealthAsync(CancellationToken ct = default)
    {
        var (payload, _) = await _requester.SendAndValidateAsync(
            () => BuildRequest(HttpMethod.Get, "/health"),
            HealthValidator,
            OkOnly,
            ct);
        return payload;
    }

    public async Task<QaUserProfile> RegisterAsync(QaRegisterRequest request, CancellationToken ct = default)
    {
        _requester.Masker.RegisterSecret(request.Password);
        var (payload, _) = await _requester.SendAndValidateAsync(
            () => BuildJsonRequest(HttpMethod.Post, "/api/v1/auth/register", request),
            UserValidator,
            CreatedOnly,
            ct);
        return payload;
    }

    public async Task<QaAuthTokens> LoginAsync(QaLoginRequest request, CancellationToken ct = default)
    {
        _requester.Masker.RegisterSecret(request.Password);
        var (payload, _) = await _requester.SendAndValidateAsync(
            () => BuildJsonRequest(HttpMethod.Post, "/api/v1/auth/login", request),
            AuthTokensValidator,
            OkOnly,
            ct);

        _requester.Masker.RegisterSecret(payload.AccessToken);
        _requester.Masker.RegisterSecret(payload.RefreshToken);
        return payload;
    }

    public async Task<QaAuthTokens> RefreshAsync(string refreshToken, CancellationToken ct = default)
    {
        _requester.Masker.RegisterSecret(refreshToken);
        var (payload, _) = await _requester.SendAndValidateAsync(
            () => BuildJsonRequest(HttpMethod.Post, "/api/v1/auth/refresh", new QaRefreshTokenRequest(refreshToken)),
            AuthTokensValidator,
            OkOnly,
            ct);

        _requester.Masker.RegisterSecret(payload.AccessToken);
        _requester.Masker.RegisterSecret(payload.RefreshToken);
        return payload;
    }

    public async Task LogoutAsync(string? refreshToken = null, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(refreshToken))
        {
            _requester.Masker.RegisterSecret(refreshToken);
        }

        await _requester.SendAsync(
            () => BuildJsonRequest(HttpMethod.Post, "/api/v1/auth/logout", new QaLogoutRequest(refreshToken)),
            NoContentOnly,
            ct);
    }

    public async Task<QaUserProfile> GetMeAsync(CancellationToken ct = default)
    {
        var (payload, _) = await _requester.SendAndValidateAsync(
            () => BuildRequest(HttpMethod.Get, "/api/v1/auth/me"),
            UserValidator,
            OkOnly,
            ct);
        return payload;
    }

    public async Task<IReadOnlyList<QaProduct>> ListProductsAsync(int limit = 50, int offset = 0, CancellationToken ct = default)
    {
        var (items, raw) = await _requester.SendAndValidateAsync<List<QaProduct>>(
            () => BuildRequest(HttpMethod.Get, $"/api/v1/products?limit={limit}&offset={offset}"),
            validator: null,
            OkOnly,
            ct);

        foreach (var item in items)
        {
            await EnsureValidAsync(item, ProductValidator, raw.RawBody, ct);
        }

        return items;
    }

    public async Task<QaProduct> GetProductAsync(Guid productId, CancellationToken ct = default)
    {
        var (payload, _) = await _requester.SendAndValidateAsync(
            () => BuildRequest(HttpMethod.Get, $"/api/v1/products/{productId:D}"),
            ProductValidator,
            OkOnly,
            ct);
        return payload;
    }

    public async Task<QaProduct> CreateProductAsync(QaCreateProductRequest request, CancellationToken ct = default)
    {
        var (payload, _) = await _requester.SendAndValidateAsync(
            () => BuildJsonRequest(HttpMethod.Post, "/api/v1/admin/products", request),
            ProductValidator,
            CreatedOnly,
            ct);
        return payload;
    }

    public async Task<QaProduct> AdjustStockAsync(Guid productId, int delta, string? reason = null, CancellationToken ct = default)
    {
        var (payload, _) = await _requester.SendAndValidateAsync(
            () => BuildJsonRequest(HttpMethod.Patch, $"/api/v1/admin/products/{productId:D}/stock", new QaAdjustStockRequest(delta, reason)),
            ProductValidator,
            OkOnly,
            ct);
        return payload;
    }

    public async Task<(QaOrder Order, QaHttpResponse Raw)> CreateOrderAsync(
        QaCreateOrderRequest request,
        string? idempotencyKey = null,
        CancellationToken ct = default)
    {
        var headers = new Dictionary<string, string>();
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            headers["Idempotency-Key"] = idempotencyKey;
        }

        return await _requester.SendAndValidateAsync(
            () => BuildJsonRequest(HttpMethod.Post, "/api/v1/orders", request, headers),
            OrderValidator,
            CreatedOrOk,
            ct);
    }

    public async Task<IReadOnlyList<QaOrder>> ListOrdersAsync(int limit = 50, int offset = 0, CancellationToken ct = default)
    {
        var (items, raw) = await _requester.SendAndValidateAsync<List<QaOrder>>(
            () => BuildRequest(HttpMethod.Get, $"/api/v1/orders?limit={limit}&offset={offset}"),
            validator: null,
            OkOnly,
            ct);

        foreach (var item in items)
        {
            await EnsureValidAsync(item, OrderValidator, raw.RawBody, ct);
        }

        return items;
    }

    public async Task<QaOrder> GetOrderAsync(Guid orderId, CancellationToken ct = default)
    {
        var (payload, _) = await _requester.SendAndValidateAsync(
            () => BuildRequest(HttpMethod.Get, $"/api/v1/orders/{orderId:D}"),
            OrderValidator,
            OkOnly,
            ct);
        return payload;
    }

    public async Task<QaOrder> CancelOrderAsync(Guid orderId, CancellationToken ct = default)
    {
        var (payload, _) = await _requester.SendAndValidateAsync(
            () => BuildRequest(HttpMethod.Post, $"/api/v1/orders/{orderId:D}/cancel"),
            OrderValidator,
            OkOnly,
            ct);
        return payload;
    }

    public async Task<QaOrder> AdvanceOrderAsync(Guid orderId, CancellationToken ct = default)
    {
        var (payload, _) = await _requester.SendAndValidateAsync(
            () => BuildRequest(HttpMethod.Post, $"/api/v1/orders/{orderId:D}/advance"),
            OrderValidator,
            OkOnly,
            ct);
        return payload;
    }

    public async Task<(QaProblemDetails Problem, QaHttpResponse Raw)> ExpectProblemAsync(
        HttpMethod method,
        string path,
        object? body,
        HttpStatusCode expectedStatus,
        IReadOnlyDictionary<string, string>? extraHeaders = null,
        CancellationToken ct = default)
    {
        return await _requester.SendAndValidateAsync(
            () => body is null
                ? BuildRequest(method, path, extraHeaders)
                : BuildJsonRequest(method, path, body, extraHeaders),
            ProblemValidator,
            new[] { expectedStatus },
            ct);
    }

    public Task<QaHttpResponse> RawAsync(
        HttpMethod method,
        string path,
        string? rawJsonBody = null,
        IReadOnlyDictionary<string, string>? extraHeaders = null,
        IReadOnlyList<HttpStatusCode>? expectedStatuses = null,
        CancellationToken ct = default)
    {
        return _requester.SendAsync(
            () =>
            {
                var req = BuildRequest(method, path, extraHeaders);
                if (rawJsonBody is not null)
                {
                    req.Content = new StringContent(rawJsonBody, Encoding.UTF8, "application/json");
                }

                return req;
            },
            expectedStatuses,
            ct);
    }

    private async Task EnsureValidAsync<T>(T instance, IValidator<T> validator, string rawBody, CancellationToken ct)
    {
        var result = await validator.ValidateAsync(instance, ct);
        if (!result.IsValid)
        {
            var errors = result.Errors.Select(e => $"{e.PropertyName}: {e.ErrorMessage}").ToList();
            throw new ContractValidationException(typeof(T).Name, errors, rawBody, _requester.Masker);
        }
    }

    private HttpRequestMessage BuildRequest(
        HttpMethod method,
        string path,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (!string.IsNullOrWhiteSpace(_bearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _bearerToken);
        }

        if (extraHeaders is not null)
        {
            foreach (var (key, val) in extraHeaders)
            {
                request.Headers.TryAddWithoutValidation(key, val);
            }
        }

        return request;
    }

    private HttpRequestMessage BuildJsonRequest(
        HttpMethod method,
        string path,
        object payload,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        var request = BuildRequest(method, path, extraHeaders);
        var json = JsonSerializer.Serialize(payload, ResilientHttpRequester.JsonOptions);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return request;
    }
}
