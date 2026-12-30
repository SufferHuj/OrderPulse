using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderPulse.Api.Configuration;
using OrderPulse.Api.Data;
using OrderPulse.Api.Dtos;
using OrderPulse.Api.Errors;
using OrderPulse.Fulfillment.Contracts;
using OrderPulse.Fulfillment.Messaging;
using OrderPulse.Fulfillment.Options;
using OrderPulse.Fulfillment.Realtime;

namespace OrderPulse.Api.Endpoints;

internal static class HealthAndInternalEndpoints
{
    public static void MapHealthAndInternalEndpoints(this WebApplication app, RouteGroupBuilder v1)
    {
        app.MapGet("/health", HandleHealthAsync)
            .WithTags("Health")
            .Produces<HealthStatusResponse>(StatusCodes.Status200OK)
            .Produces<HealthStatusResponse>(StatusCodes.Status503ServiceUnavailable)
            .AllowAnonymous();

        // Hidden cross-process Worker -> API SignalR bridge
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
            !EndpointSecurityHelpers.FixedTimeStringEquals(configuredSecret, providedSecret))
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
        TimeProvider timeProvider,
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
            timeProvider.GetUtcNow());

        return isHealthy
            ? Results.Ok(payload)
            : Results.Json(payload, OrderPulseJson.SerializerOptions, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}
