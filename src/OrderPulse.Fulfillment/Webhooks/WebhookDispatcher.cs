using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderPulse.Fulfillment.Options;
using OrderPulse.Fulfillment.Security;

namespace OrderPulse.Fulfillment.Webhooks;

public interface IWebhookDispatcher
{
    Task DispatchAsync(string eventName, Guid messageId, string jsonBody, CancellationToken cancellationToken = default);
}

public sealed class WebhookDispatcher : IWebhookDispatcher
{
    public const string EventHeader = "X-OrderPulse-Event";
    public const string DeliveryHeader = "X-OrderPulse-Delivery";
    public const string SignatureHeader = "X-OrderPulse-Signature";

    private readonly HttpClient _httpClient;
    private readonly IOptionsMonitor<WebhookOptions> _options;
    private readonly ILogger<WebhookDispatcher> _logger;

    public WebhookDispatcher(
        HttpClient httpClient,
        IOptionsMonitor<WebhookOptions> options,
        ILogger<WebhookDispatcher> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
    }

    public async Task DispatchAsync(string eventName, Guid messageId, string jsonBody, CancellationToken cancellationToken = default)
    {
        var opts = _options.CurrentValue;
        if (string.IsNullOrWhiteSpace(opts.TargetUrl))
        {
            return;
        }

        var maxAttempts = Math.Max(1, opts.MaxRetries);
        var baseDelayMs = Math.Max(10, opts.InitialRetryDelayMs);
        var signature = string.IsNullOrEmpty(opts.SigningSecret)
            ? string.Empty
            : HmacSigner.ComputeSignature(jsonBody, opts.SigningSecret);

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, opts.TargetUrl)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation(EventHeader, eventName);
            request.Headers.TryAddWithoutValidation(DeliveryHeader, messageId.ToString("D"));
            if (!string.IsNullOrEmpty(signature))
            {
                request.Headers.TryAddWithoutValidation(SignatureHeader, signature);
            }

            try
            {
                using var response = await _httpClient.SendAsync(request, cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }

                var statusCode = (int)response.StatusCode;
                if (statusCode < 500 || attempt == maxAttempts)
                {
                    _logger.LogWarning(
                        "Webhook delivery {MessageId} ({EventName}) failed with HTTP {StatusCode} on attempt {Attempt}/{MaxAttempts}.",
                        messageId,
                        eventName,
                        statusCode,
                        attempt,
                        maxAttempts);
                    return;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                if (attempt == maxAttempts)
                {
                    _logger.LogWarning(
                        ex,
                        "Webhook delivery {MessageId} ({EventName}) exhausted {MaxAttempts} attempts.",
                        messageId,
                        eventName,
                        maxAttempts);
                    return;
                }
            }

            var backoffMs = baseDelayMs * (1 << (attempt - 1));
            await Task.Delay(backoffMs, cancellationToken);
        }
    }
}
