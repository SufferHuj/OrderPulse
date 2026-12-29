using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using OrderPulse.QaFramework.Security;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace OrderPulse.QaFramework.Webhooks;

public sealed record CapturedWebhook(
    string Path,
    string EventType,
    string DeliveryId,
    string Signature,
    string RawBody,
    int ResponseStatusCode);

public sealed class WebhookMockServer : IDisposable
{
    public const string WebhookPath = "/webhooks/orderpulse";
    private const string DefaultScenarioState = "Started";

    private readonly WireMockServer _server;
    private readonly SecretMasker _masker;

    public WebhookMockServer(SecretMasker? masker = null)
    {
        _masker = masker ?? new SecretMasker();
        _server = WireMockServer.Start();
        ConfigureDefaultSuccessEndpoint();
    }

    public string BaseUrl => _server.Url ?? throw new InvalidOperationException("WireMockServer URL is unavailable.");
    public string TargetUrl => $"{BaseUrl.TrimEnd('/')}{WebhookPath}";

    public void ResetAndConfigureSuccess()
    {
        _server.Reset();
        ConfigureDefaultSuccessEndpoint();
    }

    public void ConfigureTransientFailureThenSuccess(string deliveryId)
    {
        var scenario = $"webhook-retry-{deliveryId}";

        _server
            .Given(Request.Create()
                .WithPath(WebhookPath)
                .UsingPost()
                .WithHeader("X-OrderPulse-Delivery", deliveryId))
            .InScenario(scenario)
            .WillSetStateTo("FirstAttemptFailed")
            .RespondWith(Response.Create()
                .WithStatusCode(503)
                .WithBody("{\"status\":\"temporary_unavailable\"}"));

        _server
            .Given(Request.Create()
                .WithPath(WebhookPath)
                .UsingPost()
                .WithHeader("X-OrderPulse-Delivery", deliveryId))
            .InScenario(scenario)
            .WhenStateIs("FirstAttemptFailed")
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithBody("{\"status\":\"accepted_after_retry\"}"));
    }

    public void ConfigureFirstCallFailureForEvent(string eventName, string scenarioName = "transient-503-once")
    {
        _server.Reset();

        _server
            .Given(Request.Create()
                .WithPath(WebhookPath)
                .UsingPost()
                .WithHeader("X-OrderPulse-Event", eventName))
            .InScenario(scenarioName)
            .WhenStateIs(DefaultScenarioState)
            .WillSetStateTo("Recovered")
            .RespondWith(Response.Create()
                .WithStatusCode(503)
                .WithBody("{\"status\":\"transient_failure\"}"));

        _server
            .Given(Request.Create()
                .WithPath(WebhookPath)
                .UsingPost()
                .WithHeader("X-OrderPulse-Event", eventName))
            .InScenario(scenarioName)
            .WhenStateIs("Recovered")
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithBody("{\"status\":\"ok\"}"));

        ConfigureDefaultSuccessEndpoint(priority: 100);
    }

    public IReadOnlyList<CapturedWebhook> GetCapturedWebhooks()
    {
        var list = new List<CapturedWebhook>();
        foreach (var entry in _server.LogEntries)
        {
            var req = entry.RequestMessage;
            if (req is null || !string.Equals(req.Path, WebhookPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var eventType = GetFirstHeader(req.Headers, "X-OrderPulse-Event");
            var deliveryId = GetFirstHeader(req.Headers, "X-OrderPulse-Delivery");
            var signature = GetFirstHeader(req.Headers, "X-OrderPulse-Signature");
            var status = Convert.ToInt32(entry.ResponseMessage?.StatusCode ?? 0);

            list.Add(new CapturedWebhook(
                req.Path,
                eventType,
                deliveryId,
                signature,
                req.Body ?? string.Empty,
                status));
        }

        return list;
    }

    public async Task<CapturedWebhook> WaitForWebhookAsync(
        Func<CapturedWebhook, bool> predicate,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            var match = GetCapturedWebhooks().FirstOrDefault(predicate);
            if (match is not null)
            {
                return match;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), ct);
        }

        var count = GetCapturedWebhooks().Count;
        throw new TimeoutException(
            _masker.MaskText($"Timed out after {timeout.TotalSeconds:0.##}s waiting for matching webhook (captured={count})."));
    }

    public static bool VerifyHmacSignature(CapturedWebhook webhook, string signingSecret)
    {
        ArgumentNullException.ThrowIfNull(webhook);
        if (string.IsNullOrEmpty(signingSecret) ||
            string.IsNullOrWhiteSpace(webhook.Signature) ||
            !webhook.Signature.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var hash = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(signingSecret),
            Encoding.UTF8.GetBytes(webhook.RawBody));
        var expected = "sha256=" + Convert.ToHexString(hash).ToLowerInvariant();

        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expected),
            Encoding.ASCII.GetBytes(webhook.Signature.Trim().ToLowerInvariant()));
    }

    private void ConfigureDefaultSuccessEndpoint(int priority = 10)
    {
        _server
            .Given(Request.Create().WithPath(WebhookPath).UsingPost())
            .AtPriority(priority)
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody("{\"received\":true}"));
    }

    private static string GetFirstHeader(IDictionary<string, WireMock.Types.WireMockList<string>>? headers, string key)
    {
        if (headers is null)
        {
            return string.Empty;
        }

        foreach (var kvp in headers)
        {
            if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return kvp.Value.FirstOrDefault() ?? string.Empty;
            }
        }

        return string.Empty;
    }

    public void Dispose()
    {
        _server.Stop();
        _server.Dispose();
    }
}
