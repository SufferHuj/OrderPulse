using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderPulse.Api.Configuration;
using OrderPulse.Api.Data;
using OrderPulse.Api.Data.Entities;
using OrderPulse.Api.Dtos;
using OrderPulse.Api.Errors;
using OrderPulse.Api.Services;
using OrderPulse.Fulfillment.Contracts;
using OrderPulse.Fulfillment.Messaging;
using OrderPulse.Fulfillment.Options;
using OrderPulse.Fulfillment.Realtime;

namespace OrderPulse.Api.Endpoints;

public static class ApiEndpoints
{
    public const string OperatorOrAdminPolicy = "OperatorOrAdmin";
    public const string AdminOnlyPolicy = "AdminOnly";

    public static void MapOrderPulseEndpoints(this WebApplication app)
    {
        app.MapGet("/health", HandleHealthAsync)
            .WithTags("Health")
            .Produces<HealthStatusResponse>(StatusCodes.Status200OK)
            .Produces<HealthStatusResponse>(StatusCodes.Status503ServiceUnavailable)
            .AllowAnonymous();

        var v1 = app.MapGroup("/api/v1");

        // Auth
        var auth = v1.MapGroup("/auth").WithTags("Auth");

        auth.MapPost("/register", async (
                [FromBody] RegisterRequest request,
                AuthService authService,
                CancellationToken ct) =>
            {
                var created = await authService.RegisterAsync(request, ct);
                return Results.Created($"/api/v1/auth/me", created);
            })
            .Produces<UserProfileResponse>(StatusCodes.Status201Created)
            .Produces<ProblemDetails>(StatusCodes.Status409Conflict)
            .Produces<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)
            .AllowAnonymous();

        auth.MapPost("/login", async (
                [FromBody] LoginRequest request,
                AuthService authService,
                CancellationToken ct) =>
            {
                var tokens = await authService.LoginAsync(request, ct);
                return Results.Ok(tokens);
            })
            .Produces<AuthTokensResponse>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
            .AllowAnonymous();

        auth.MapPost("/refresh", async (
                [FromBody] RefreshTokenRequest request,
                AuthService authService,
                CancellationToken ct) =>
            {
                var tokens = await authService.RefreshAsync(request, ct);
                return Results.Ok(tokens);
            })
            .Produces<AuthTokensResponse>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
            .AllowAnonymous();

        auth.MapPost("/logout", async (
                HttpContext httpContext,
                AuthService authService,
                CancellationToken ct) =>
            {
                var userId = GetRequiredUserId(httpContext.User);
                LogoutRequest? body = null;
                if (httpContext.Request.ContentLength is > 0)
                {
                    body = await httpContext.Request.ReadFromJsonAsync<LogoutRequest>(OrderPulseJson.SerializerOptions, ct);
                }

                await authService.LogoutAsync(userId, body?.RefreshToken, ct);
                return Results.NoContent();
            })
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
            .RequireAuthorization();

        auth.MapGet("/me", async (
                ClaimsPrincipal principal,
                AuthService authService,
                CancellationToken ct) =>
            {
                var userId = GetRequiredUserId(principal);
                var profile = await authService.GetMeAsync(userId, ct);
                return Results.Ok(profile);
            })
            .Produces<UserProfileResponse>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
            .RequireAuthorization();

        // Catalog / Products
        var products = v1.MapGroup("/products").WithTags("Products");

        products.MapGet("/", async (
                ProductService productService,
                [FromQuery] int? limit,
                [FromQuery] int? offset,
                CancellationToken ct) =>
            {
                var items = await productService.ListProductsAsync(limit ?? 50, offset ?? 0, ct);
                return Results.Ok(items);
            })
            .Produces<IReadOnlyList<ProductResponse>>(StatusCodes.Status200OK)
            .AllowAnonymous();

        products.MapGet("/{id:guid}", async (
                Guid id,
                ProductService productService,
                CancellationToken ct) =>
            {
                var product = await productService.GetProductAsync(id, ct);
                return Results.Ok(product);
            })
            .Produces<ProductResponse>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status404NotFound)
            .AllowAnonymous();

        // Admin & Operator Inventory Management
        var admin = v1.MapGroup("/admin").WithTags("Admin");

        admin.MapPost("/products", async (
                [FromBody] CreateProductRequest request,
                ProductService productService,
                CancellationToken ct) =>
            {
                var created = await productService.CreateProductAsync(request, ct);
                return Results.Created($"/api/v1/products/{created.Id}", created);
            })
            .Produces<ProductResponse>(StatusCodes.Status201Created)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
            .Produces<ProblemDetails>(StatusCodes.Status403Forbidden)
            .Produces<ProblemDetails>(StatusCodes.Status409Conflict)
            .Produces<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)
            .RequireAuthorization(AdminOnlyPolicy);

        admin.MapPatch("/products/{id:guid}/stock", async (
                Guid id,
                [FromBody] AdjustStockRestRequest request,
                ProductService productService,
                CancellationToken ct) =>
            {
                var updated = await productService.AdjustStockAsync(id, request.Delta, ct);
                return Results.Ok(updated);
            })
            .Produces<ProductResponse>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
            .Produces<ProblemDetails>(StatusCodes.Status403Forbidden)
            .Produces<ProblemDetails>(StatusCodes.Status404NotFound)
            .Produces<ProblemDetails>(StatusCodes.Status409Conflict)
            .RequireAuthorization(OperatorOrAdminPolicy);

        // Orders
        var orders = v1.MapGroup("/orders").WithTags("Orders").RequireAuthorization();

        orders.MapPost("/", async (
                HttpContext httpContext,
                [FromBody] CreateOrderRequest request,
                OrderService orderService,
                CancellationToken ct) =>
            {
                var userId = GetRequiredUserId(httpContext.User);
                var idempotencyKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault();
                var correlationId = httpContext.Request.Headers["X-Correlation-Id"].FirstOrDefault() ?? httpContext.TraceIdentifier;

                var outcome = await orderService.CreateOrderAsync(userId, request, idempotencyKey, correlationId, ct);
                if (outcome.IsIdempotentReplay)
                {
                    httpContext.Response.Headers["X-Idempotent-Replay"] = "true";
                    return Results.Ok(outcome.Order);
                }

                return Results.Created($"/api/v1/orders/{outcome.Order.Id}", outcome.Order);
            })
            .Produces<OrderResponse>(StatusCodes.Status201Created)
            .Produces<OrderResponse>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
            .Produces<ProblemDetails>(StatusCodes.Status404NotFound)
            .Produces<ProblemDetails>(StatusCodes.Status409Conflict)
            .Produces<ProblemDetails>(StatusCodes.Status422UnprocessableEntity);

        orders.MapGet("/", async (
                ClaimsPrincipal principal,
                OrderService orderService,
                [FromQuery] int? limit,
                [FromQuery] int? offset,
                CancellationToken ct) =>
            {
                var (userId, role) = GetRequiredUserAndRole(principal);
                var list = await orderService.ListOrdersAsync(userId, role, limit ?? 50, offset ?? 0, ct);
                return Results.Ok(list);
            })
            .Produces<IReadOnlyList<OrderResponse>>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized);

        orders.MapGet("/{id:guid}", async (
                Guid id,
                ClaimsPrincipal principal,
                OrderService orderService,
                CancellationToken ct) =>
            {
                var (userId, role) = GetRequiredUserAndRole(principal);
                var order = await orderService.GetOrderAsync(id, userId, role, ct);
                return Results.Ok(order);
            })
            .Produces<OrderResponse>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
            .Produces<ProblemDetails>(StatusCodes.Status403Forbidden)
            .Produces<ProblemDetails>(StatusCodes.Status404NotFound);

        orders.MapPost("/{id:guid}/cancel", async (
                Guid id,
                HttpContext httpContext,
                OrderService orderService,
                CancellationToken ct) =>
            {
                var (userId, role) = GetRequiredUserAndRole(httpContext.User);
                var correlationId = httpContext.Request.Headers["X-Correlation-Id"].FirstOrDefault() ?? httpContext.TraceIdentifier;
                var cancelled = await orderService.CancelOrderAsync(id, userId, role, correlationId, ct);
                return Results.Ok(cancelled);
            })
            .Produces<OrderResponse>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
            .Produces<ProblemDetails>(StatusCodes.Status403Forbidden)
            .Produces<ProblemDetails>(StatusCodes.Status404NotFound)
            .Produces<ProblemDetails>(StatusCodes.Status409Conflict);

        orders.MapPost("/{id:guid}/advance", async (
                Guid id,
                HttpContext httpContext,
                OrderService orderService,
                CancellationToken ct) =>
            {
                var correlationId = httpContext.Request.Headers["X-Correlation-Id"].FirstOrDefault() ?? httpContext.TraceIdentifier;
                var advanced = await orderService.AdvanceOrderAsync(id, correlationId, ct);
                return Results.Ok(advanced);
            })
            .Produces<OrderResponse>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
            .Produces<ProblemDetails>(StatusCodes.Status403Forbidden)
            .Produces<ProblemDetails>(StatusCodes.Status404NotFound)
            .Produces<ProblemDetails>(StatusCodes.Status409Conflict)
            .RequireAuthorization(OperatorOrAdminPolicy);

        // Internal cross-process Worker -> API SignalR bridge (hidden from public OpenAPI)
        v1.MapPost("/internal/realtime/notify", HandleInternalRealtimeNotifyAsync)
            .ExcludeFromDescription()
            .AllowAnonymous();
    }

    private static async Task<IResult> HandleInternalRealtimeNotifyAsync(
        HttpContext httpContext,
        [FromBody] InternalRealtimeNotificationRequest request,
        IOptions<SecurityOptions> securityOptions,
        IOrderRealtimeNotifier realtimeNotifier,
        CancellationToken ct)
    {
        var configuredSecret = securityOptions.Value.InternalApiSecret;
        var providedSecret = httpContext.Request.Headers[HttpInternalOrderRealtimeNotifier.InternalSecretHeaderName].FirstOrDefault();

        if (string.IsNullOrEmpty(configuredSecret) ||
            string.IsNullOrEmpty(providedSecret) ||
            !FixedTimeStringEquals(configuredSecret, providedSecret))
        {
            throw DomainException.Unauthorized("INVALID_INTERNAL_SECRET", "Valid X-Internal-Secret header is required.");
        }

        if (request.OrderCreated is not null)
        {
            await realtimeNotifier.NotifyOrderCreatedAsync(request.OrderCreated, ct);
        }

        if (request.OrderStatusChanged is not null)
        {
            await realtimeNotifier.NotifyOrderStatusChangedAsync(request.OrderStatusChanged, ct);
        }

        if (request.StockUpdated is not null)
        {
            await realtimeNotifier.NotifyStockUpdatedAsync(request.StockUpdated, ct);
        }

        return Results.NoContent();
    }

    private static async Task<IResult> HandleHealthAsync(
        OrderPulseDbContext db,
        IOptions<RabbitMqOptions> rabbitOptions,
        CancellationToken ct)
    {
        var pgStatus = "healthy";
        var rmqStatus = "healthy";

        try
        {
            await db.Database.ExecuteSqlRawAsync("SELECT 1", ct);
        }
        catch
        {
            pgStatus = "unhealthy";
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            var factory = RabbitMqTopologyInitializer.CreateFactory(rabbitOptions.Value);
            await using var conn = await factory.CreateConnectionAsync("orderpulse-healthcheck", cts.Token);
            if (!conn.IsOpen)
            {
                rmqStatus = "unhealthy";
            }
        }
        catch
        {
            rmqStatus = "unhealthy";
        }

        var isHealthy = pgStatus == "healthy" && rmqStatus == "healthy";
        var payload = new HealthStatusResponse(
            isHealthy ? "healthy" : "degraded",
            pgStatus,
            rmqStatus,
            DateTimeOffset.UtcNow);

        return isHealthy
            ? Results.Ok(payload)
            : Results.Json(payload, OrderPulseJson.SerializerOptions, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    private static Guid GetRequiredUserId(ClaimsPrincipal principal)
    {
        var rawId = principal.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? principal.FindFirstValue("sub");

        if (!Guid.TryParse(rawId, out var userId))
        {
            throw DomainException.Unauthorized("UNAUTHORIZED", "Valid authenticated user claim is required.");
        }

        return userId;
    }

    private static (Guid UserId, string Role) GetRequiredUserAndRole(ClaimsPrincipal principal)
    {
        var userId = GetRequiredUserId(principal);
        var role = principal.FindFirstValue(ClaimTypes.Role)
            ?? principal.FindFirstValue("role")
            ?? UserRoles.Customer;

        return (userId, role);
    }

    private static bool FixedTimeStringEquals(string left, string right)
    {
        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);
        return CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }
}
