using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderPulse.Fulfillment.Contracts;
using OrderPulse.Fulfillment.Options;

namespace OrderPulse.Fulfillment.Realtime;

public interface IOrderRealtimeNotifier
{
    Task NotifyOrderCreatedAsync(OrderEventDto payload, CancellationToken cancellationToken = default);
    Task NotifyOrderStatusChangedAsync(OrderStatusChangedEventDto payload, CancellationToken cancellationToken = default);
    Task NotifyStockUpdatedAsync(StockUpdatedEventDto payload, CancellationToken cancellationToken = default);
}

public sealed class HttpInternalOrderRealtimeNotifier : IOrderRealtimeNotifier
{
    public const string InternalSecretHeaderName = "X-Internal-Secret";

    private readonly HttpClient _httpClient;
    private readonly IOptions<FulfillmentOptions> _options;
    private readonly ILogger<HttpInternalOrderRealtimeNotifier> _logger;

    public HttpInternalOrderRealtimeNotifier(
        HttpClient httpClient,
        IOptions<FulfillmentOptions> options,
        ILogger<HttpInternalOrderRealtimeNotifier> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
    }

    public Task NotifyOrderCreatedAsync(OrderEventDto payload, CancellationToken cancellationToken = default) =>
        SendAsync(new InternalRealtimeNotificationRequest("order_created", payload, null, null), cancellationToken);

    public Task NotifyOrderStatusChangedAsync(OrderStatusChangedEventDto payload, CancellationToken cancellationToken = default) =>
        SendAsync(new InternalRealtimeNotificationRequest("order_status_changed", null, payload, null), cancellationToken);

    public Task NotifyStockUpdatedAsync(StockUpdatedEventDto payload, CancellationToken cancellationToken = default) =>
        SendAsync(new InternalRealtimeNotificationRequest("stock_updated", null, null, payload), cancellationToken);

    private async Task SendAsync(InternalRealtimeNotificationRequest request, CancellationToken cancellationToken)
    {
        var opts = _options.Value;
        if (string.IsNullOrWhiteSpace(opts.InternalApiBaseUrl))
        {
            return;
        }

        var url = $"{opts.InternalApiBaseUrl.TrimEnd('/')}/api/v1/internal/realtime/notify";
        using var message = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(request, options: OrderPulseJson.SerializerOptions)
        };

        if (!string.IsNullOrWhiteSpace(opts.InternalApiSecret))
        {
            message.Headers.TryAddWithoutValidation(InternalSecretHeaderName, opts.InternalApiSecret);
        }

        try
        {
            using var response = await _httpClient.SendAsync(message, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Internal realtime notification {NotificationType} returned HTTP {StatusCode}.",
                    request.NotificationType,
                    (int)response.StatusCode);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Failed to deliver internal realtime notification {NotificationType}.", request.NotificationType);
        }
    }
}
