using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentValidation;
using OrderPulse.QaFramework.Reporting;
using OrderPulse.QaFramework.Security;

namespace OrderPulse.QaFramework.Http;

public sealed record QaHttpResponse(
    HttpStatusCode StatusCode,
    string RawBody,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Headers,
    long ElapsedMs)
{
    public string? GetHeader(string name)
    {
        foreach (var (key, values) in Headers)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                return values.Count > 0 ? values[0] : null;
            }
        }

        return null;
    }
}

public sealed class ResilientHttpRequester
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };
    private static readonly string[] NullPayloadErrors = { "Deserialized payload was null." };

    private static readonly HashSet<HttpStatusCode> TransientStatusCodes = new()
    {
        HttpStatusCode.BadGateway,
        HttpStatusCode.ServiceUnavailable,
        HttpStatusCode.GatewayTimeout
    };

    private readonly HttpClient _httpClient;
    private readonly SecretMasker _masker;
    private readonly int _maxRetries;
    private readonly int _initialBackoffMs;

    public ResilientHttpRequester(
        HttpClient httpClient,
        SecretMasker masker,
        int maxRetries = 3,
        int initialBackoffMs = 50)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _masker = masker ?? throw new ArgumentNullException(nameof(masker));
        _maxRetries = Math.Max(0, maxRetries);
        _initialBackoffMs = Math.Max(10, initialBackoffMs);
    }

    public SecretMasker Masker => _masker;

    public async Task<QaHttpResponse> SendAsync(
        Func<HttpRequestMessage> requestFactory,
        IReadOnlyList<HttpStatusCode>? expectedStatuses = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requestFactory);

        using var firstRequest = requestFactory();
        var method = firstRequest.Method;
        var resolvedUri = ResolveUri(firstRequest.RequestUri);
        firstRequest.RequestUri = resolvedUri;
        var maskedUrl = _masker.MaskText(resolvedUri.ToString());
        var canRetry = IsRetrySafe(firstRequest);

        return await AllureSafe.StepAsync($"HTTP {method.Method} {maskedUrl}", async () =>
        {
            var maxAttempts = canRetry ? _maxRetries + 1 : 1;
            for (var attempt = 1; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var retry = attempt == 1 ? null : requestFactory();
                var request = retry ?? firstRequest;
                if (retry is not null)
                {
                    retry.RequestUri = ResolveUri(retry.RequestUri);
                    if (retry.Method != method || retry.RequestUri != resolvedUri ||
                        !IdempotencyKeys(firstRequest).SequenceEqual(IdempotencyKeys(retry)))
                    {
                        throw new InvalidOperationException("A retry must preserve the HTTP method, URI and idempotency key.");
                    }
                }
                else
                {
                    var requestBody = request.Content is not null
                        ? await request.Content.ReadAsStringAsync(cancellationToken)
                        : null;
                    var curl = CurlBuilder.BuildMaskedCurl(request, requestBody, _masker);
                    AllureSafe.AddTextAttachment("Request cURL", "text/plain", curl, ".sh");
                }

                var sw = Stopwatch.StartNew();
                try
                {
                    using var response = await _httpClient.SendAsync(request, cancellationToken);
                    var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
                    sw.Stop();

                    if (TransientStatusCodes.Contains(response.StatusCode) && attempt < maxAttempts)
                    {
                        await DelayBackoffAsync(attempt, cancellationToken);
                        continue;
                    }

                    var headers = MergeHeaders(response);
                    AttachMaskedResponse(response.StatusCode, sw.ElapsedMilliseconds, response, responseBody);

                    if (expectedStatuses is { Count: > 0 } && !expectedStatuses.Contains(response.StatusCode))
                    {
                        throw new UnexpectedStatusException(
                            response.StatusCode,
                            expectedStatuses,
                            resolvedUri.ToString(),
                            responseBody,
                            _masker);
                    }

                    return new QaHttpResponse(response.StatusCode, responseBody, headers, sw.ElapsedMilliseconds);
                }
                catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    sw.Stop();
                    if (attempt < maxAttempts)
                    {
                        await DelayBackoffAsync(attempt, cancellationToken);
                        continue;
                    }

                    throw new HttpRequestException(_masker.MaskException(ex));
                }
            }
        });
    }

    public async Task<(TResponse Payload, QaHttpResponse Raw)> SendAndValidateAsync<TResponse>(
        Func<HttpRequestMessage> requestFactory,
        IValidator<TResponse>? validator = null,
        IReadOnlyList<HttpStatusCode>? expectedStatuses = null,
        CancellationToken cancellationToken = default)
    {
        var raw = await SendAsync(requestFactory, expectedStatuses, cancellationToken);

        TResponse? deserialized;
        try
        {
            deserialized = JsonSerializer.Deserialize<TResponse>(raw.RawBody, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new ContractValidationException(
                typeof(TResponse).Name,
                new[] { $"JSON deserialization failed: {ex.Message}" },
                raw.RawBody,
                _masker);
        }

        if (deserialized is null)
        {
            throw new ContractValidationException(
                typeof(TResponse).Name,
                NullPayloadErrors,
                raw.RawBody,
                _masker);
        }

        if (validator is not null)
        {
            var validation = await validator.ValidateAsync(deserialized, cancellationToken);
            if (!validation.IsValid)
            {
                var errors = validation.Errors
                    .Select(e => $"{e.PropertyName}: {e.ErrorMessage}")
                    .ToList();
                throw new ContractValidationException(typeof(TResponse).Name, errors, raw.RawBody, _masker);
            }
        }

        return (deserialized, raw);
    }

    private static IEnumerable<string> IdempotencyKeys(HttpRequestMessage request) =>
        request.Headers.TryGetValues("Idempotency-Key", out var values) ? values : [];

    public static bool IsRetrySafe(HttpRequestMessage request)
    {
        var method = request.Method;
        if (method == HttpMethod.Get ||
            method == HttpMethod.Head ||
            method == HttpMethod.Options ||
            method == HttpMethod.Put ||
            method == HttpMethod.Delete)
        {
            return true;
        }

        return method == HttpMethod.Post && IdempotencyKeys(request).Any(v => !string.IsNullOrWhiteSpace(v));
    }

    private Uri ResolveUri(Uri? requestUri)
    {
        if (requestUri is null)
        {
            return _httpClient.BaseAddress ?? new Uri("http://127.0.0.1:5000/");
        }

        if (requestUri.IsAbsoluteUri)
        {
            return requestUri;
        }

        if (_httpClient.BaseAddress is not null)
        {
            return new Uri(_httpClient.BaseAddress, requestUri);
        }

        return requestUri;
    }

    private void AttachMaskedResponse(
        HttpStatusCode statusCode,
        long elapsedMs,
        HttpResponseMessage response,
        string rawBody)
    {
        var allHeaders = response.Headers
            .Concat(response.Content.Headers);

        var maskedHeaders = _masker.MaskHeaders(allHeaders);
        var bodyNode = string.IsNullOrWhiteSpace(rawBody) ? null : _masker.MaskBody(rawBody);

        var envelope = new JsonObject
        {
            ["status_code"] = (int)statusCode,
            ["elapsed_ms"] = elapsedMs,
            ["headers"] = JsonSerializer.SerializeToNode(maskedHeaders),
            ["body"] = bodyNode
        };

        AllureSafe.AddTextAttachment(
            $"Response {(int)statusCode}",
            "application/json",
            envelope.ToJsonString(IndentedJsonOptions),
            ".json");
    }

    private static Dictionary<string, IReadOnlyList<string>> MergeHeaders(HttpResponseMessage response)
    {
        var dict = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in response.Headers)
        {
            dict[h.Key] = h.Value.ToList();
        }

        foreach (var h in response.Content.Headers)
        {
            dict[h.Key] = h.Value.ToList();
        }

        return dict;
    }

    private Task DelayBackoffAsync(int attempt, CancellationToken cancellationToken)
    {
        var delayMs = _initialBackoffMs * (1 << (attempt - 1));
        return Task.Delay(delayMs, cancellationToken);
    }
}
