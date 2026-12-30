using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using OrderPulse.Api.Dtos;
using OrderPulse.Api.Services;

namespace OrderPulse.Api.Endpoints;

internal static class OrderEndpoints
{
    public static void MapOrderEndpoints(this RouteGroupBuilder v1)
    {
        var orders = v1.MapGroup("/orders").WithTags("Orders").RequireAuthorization();

        orders.MapPost("/", async (
                HttpContext httpContext,
                [FromBody] CreateOrderRequest request,
                IOrderService orderService,
                CancellationToken ct) =>
            {
                var userId = EndpointSecurityHelpers.GetRequiredUserId(httpContext.User);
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
                IOrderService orderService,
                [FromQuery] int? limit,
                [FromQuery] int? offset,
                CancellationToken ct) =>
            {
                var (userId, role) = EndpointSecurityHelpers.GetRequiredUserAndRole(principal);
                return Results.Ok(await orderService.ListOrdersAsync(userId, role, limit ?? 50, offset ?? 0, ct));
            })
            .Produces<IReadOnlyList<OrderResponse>>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized);

        orders.MapGet("/{id:guid}", async (
                Guid id,
                ClaimsPrincipal principal,
                IOrderService orderService,
                CancellationToken ct) =>
            {
                var (userId, role) = EndpointSecurityHelpers.GetRequiredUserAndRole(principal);
                return Results.Ok(await orderService.GetOrderAsync(id, userId, role, ct));
            })
            .Produces<OrderResponse>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
            .Produces<ProblemDetails>(StatusCodes.Status403Forbidden)
            .Produces<ProblemDetails>(StatusCodes.Status404NotFound);

        orders.MapPost("/{id:guid}/cancel", async (
                Guid id,
                HttpContext httpContext,
                IOrderService orderService,
                CancellationToken ct) =>
            {
                var (userId, role) = EndpointSecurityHelpers.GetRequiredUserAndRole(httpContext.User);
                var correlationId = httpContext.Request.Headers["X-Correlation-Id"].FirstOrDefault() ?? httpContext.TraceIdentifier;
                return Results.Ok(await orderService.CancelOrderAsync(id, userId, role, correlationId, ct));
            })
            .Produces<OrderResponse>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
            .Produces<ProblemDetails>(StatusCodes.Status403Forbidden)
            .Produces<ProblemDetails>(StatusCodes.Status404NotFound)
            .Produces<ProblemDetails>(StatusCodes.Status409Conflict);

        orders.MapPost("/{id:guid}/advance", async (
                Guid id,
                HttpContext httpContext,
                IOrderService orderService,
                CancellationToken ct) =>
            {
                var correlationId = httpContext.Request.Headers["X-Correlation-Id"].FirstOrDefault() ?? httpContext.TraceIdentifier;
                return Results.Ok(await orderService.AdvanceOrderAsync(id, correlationId, ct));
            })
            .Produces<OrderResponse>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
            .Produces<ProblemDetails>(StatusCodes.Status403Forbidden)
            .Produces<ProblemDetails>(StatusCodes.Status404NotFound)
            .Produces<ProblemDetails>(StatusCodes.Status409Conflict)
            .RequireAuthorization(ApiEndpoints.OperatorOrAdminPolicy);
    }
}
