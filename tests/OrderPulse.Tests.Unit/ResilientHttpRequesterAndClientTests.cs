using System.Net;
using System.Text;
using FluentAssertions;
using OrderPulse.QaFramework.Api;
using OrderPulse.QaFramework.Contracts;
using OrderPulse.QaFramework.Http;
using OrderPulse.QaFramework.OpenApi;
using OrderPulse.QaFramework.Security;
using OrderPulse.QaFramework.Webhooks;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Xunit;

namespace OrderPulse.Tests.Unit;

public sealed class ResilientHttpRequesterAndClientTests : IDisposable
{
    private readonly WireMockServer _server = WireMockServer.Start();
    private readonly SecretMasker _masker = new(new[] { "TopSecretLeakValue!77" });

    [Fact]
    public async Task GetRequest_RetriesOnTransient503_AndSucceeds()
    {
        _server
            .Given(Request.Create().WithPath("/api/v1/health-retry").UsingGet())
            .InScenario("get-retry")
            .WillSetStateTo("Attempt2")
            .RespondWith(Response.Create().WithStatusCode(503).WithBody("{\"status\":\"booting\"}"));

        _server
            .Given(Request.Create().WithPath("/api/v1/health-retry").UsingGet())
            .InScenario("get-retry")
            .WhenStateIs("Attempt2")
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithBody("{\"status\":\"healthy\",\"postgres\":\"healthy\",\"rabbit_mq\":\"healthy\",\"timestamp\":\"2026-12-29T00:00:00Z\"}"));

        using var httpClient = new HttpClient { BaseAddress = new Uri(_server.Url!) };
        var requester = new ResilientHttpRequester(httpClient, _masker, maxRetries: 2, initialBackoffMs: 15);

        var (payload, raw) = await requester.SendAndValidateAsync(
            () => new HttpRequestMessage(HttpMethod.Get, "/api/v1/health-retry"),
            new QaHealthStatusValidator(),
            new[] { HttpStatusCode.OK });

        raw.StatusCode.Should().Be(HttpStatusCode.OK);
        payload.Status.Should().Be("healthy");
        _server.LogEntries.Should().HaveCount(2);
    }

    [Fact]
    public async Task PostWithoutIdempotencyKey_NeverRetriesOn503_AndMasksException()
    {
        _server
            .Given(Request.Create().WithPath("/api/v1/non-idempotent").UsingPost())
            .RespondWith(Response.Create()
                .WithStatusCode(503)
                .WithBody("{\"detail\":\"Downstream token TopSecretLeakValue!77 failed\"}"));

        using var httpClient = new HttpClient { BaseAddress = new Uri(_server.Url!) };
        var requester = new ResilientHttpRequester(httpClient, _masker, maxRetries: 3, initialBackoffMs: 15);

        var act = async () => await requester.SendAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "/api/v1/non-idempotent")
            {
                Content = new StringContent("{\"amount\":10}", Encoding.UTF8, "application/json")
            },
            new[] { HttpStatusCode.Created });

        var ex = await act.Should().ThrowAsync<UnexpectedStatusException>();
        ex.Which.ActualStatus.Should().Be(HttpStatusCode.ServiceUnavailable);
        ex.Which.Message.Should().NotContain("TopSecretLeakValue!77");
        ex.Which.MaskedResponseBody.Should().Contain(SecretMasker.MaskPlaceholder);
        _server.LogEntries.Should().HaveCount(1, "POST without Idempotency-Key must never be retried");
    }

    [Fact]
    public async Task PostWithIdempotencyKey_RetriesOn503_AndSucceeds()
    {
        _server
            .Given(Request.Create()
                .WithPath("/api/v1/orders")
                .UsingPost()
                .WithHeader("Idempotency-Key", "idem-unit-123"))
            .InScenario("post-idem-retry")
            .WillSetStateTo("SecondTry")
            .RespondWith(Response.Create().WithStatusCode(503));

        var validOrderJson = """
            {
              "id": "11111111-1111-1111-1111-111111111111",
              "user_id": "22222222-2222-2222-2222-222222222222",
              "status": "Reserved",
              "currency": "RUB",
              "total_amount": 500.00,
              "auto_fulfill": false,
              "idempotency_key": "idem-unit-123",
              "created_at": "2026-12-29T00:00:00Z",
              "updated_at": "2026-12-29T00:00:00Z",
              "items": [
                {
                  "id": "33333333-3333-3333-3333-333333333333",
                  "product_id": "44444444-4444-4444-4444-444444444444",
                  "sku": "SKU-TEST",
                  "name": "Test Item",
                  "quantity": 2,
                  "unit_price": 250.00,
                  "line_total": 500.00
                }
              ]
            }
            """;

        _server
            .Given(Request.Create()
                .WithPath("/api/v1/orders")
                .UsingPost()
                .WithHeader("Idempotency-Key", "idem-unit-123"))
            .InScenario("post-idem-retry")
            .WhenStateIs("SecondTry")
            .RespondWith(Response.Create().WithStatusCode(201).WithBody(validOrderJson));

        using var httpClient = new HttpClient { BaseAddress = new Uri(_server.Url!) };
        var requester = new ResilientHttpRequester(httpClient, _masker, maxRetries: 2, initialBackoffMs: 15);
        var client = new OrderPulseApiClient(requester).WithToken("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.signature123");

        var (order, raw) = await client.CreateOrderAsync(
            new QaCreateOrderRequest(new[] { new QaCreateOrderItemRequest(Guid.Parse("44444444-4444-4444-4444-444444444444"), 2) }),
            idempotencyKey: "idem-unit-123");

        raw.StatusCode.Should().Be(HttpStatusCode.Created);
        order.TotalAmount.Should().Be(500.00m);
        _server.LogEntries.Should().HaveCount(2);
    }

    [Fact]
    public async Task ContractValidationFailure_ThrowsMaskedContractValidationException()
    {
        // Violates stock_available + stock_reserved == stock_total (5 + 5 != 20) and embeds a secret
        var brokenProductJson = """
            {
              "id": "11111111-1111-1111-1111-111111111111",
              "sku": "SKU-BROKEN",
              "name": "TopSecretLeakValue!77",
              "price": 100.00,
              "currency": "RUB",
              "stock_total": 20,
              "stock_available": 5,
              "stock_reserved": 5,
              "is_active": true,
              "updated_at": "2026-12-29T00:00:00Z"
            }
            """;

        _server
            .Given(Request.Create().WithPath("/api/v1/products/11111111-1111-1111-1111-111111111111").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody(brokenProductJson));

        using var httpClient = new HttpClient { BaseAddress = new Uri(_server.Url!) };
        var client = new OrderPulseApiClient(new ResilientHttpRequester(httpClient, _masker));

        var act = async () => await client.GetProductAsync(Guid.Parse("11111111-1111-1111-1111-111111111111"));

        var ex = await act.Should().ThrowAsync<ContractValidationException>();
        ex.Which.Message.Should().NotContain("TopSecretLeakValue!77");
        ex.Which.ValidationErrors.Should().Contain(e => e.Contains("conservation", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task WebhookMockServer_CapturesRetriesAndVerifiesHmacSignature()
    {
        using var webhookMock = new WebhookMockServer(_masker);
        webhookMock.ConfigureTransientFailureThenSuccess("msg-001");

        const string secret = "unit-hmac-secret";
        const string payload = "{\"order_id\":\"123\",\"status\":\"Reserved\"}";
        var hmacBytes = System.Security.Cryptography.HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes(payload));
        var signature = "sha256=" + Convert.ToHexString(hmacBytes).ToLowerInvariant();

        using var http = new HttpClient();
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, webhookMock.TargetUrl)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("X-OrderPulse-Event", "order.created");
            req.Headers.TryAddWithoutValidation("X-OrderPulse-Delivery", "msg-001");
            req.Headers.TryAddWithoutValidation("X-OrderPulse-Signature", signature);
            await http.SendAsync(req);
        }

        var succeeded = await webhookMock.WaitForWebhookAsync(
            w => w.DeliveryId == "msg-001" && w.ResponseStatusCode == 200,
            TimeSpan.FromSeconds(2));

        WebhookMockServer.VerifyHmacSignature(succeeded, secret).Should().BeTrue();
        WebhookMockServer.VerifyHmacSignature(succeeded, "wrong-secret").Should().BeFalse();
    }

    [Fact]
    public async Task OpenApiContractValidator_ValidatesLiveSchemaAndDetectsViolations()
    {
        const string miniOpenApi = """
            {
              "openapi": "3.0.1",
              "info": { "title": "OrderPulse Test API", "version": "v1" },
              "paths": {
                "/health": {
                  "get": {
                    "responses": {
                      "200": {
                        "description": "OK",
                        "content": {
                          "application/json": {
                            "schema": { "$ref": "#/components/schemas/HealthStatus" }
                          }
                        }
                      }
                    }
                  }
                }
              },
              "components": {
                "schemas": {
                  "HealthStatus": {
                    "type": "object",
                    "required": ["status", "postgres"],
                    "properties": {
                      "status": { "type": "string" },
                      "postgres": { "type": "string" }
                    }
                  }
                }
              }
            }
            """;

        _server
            .Given(Request.Create().WithPath("/swagger/v1/swagger.json").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody(miniOpenApi));

        using var httpClient = new HttpClient { BaseAddress = new Uri(_server.Url!) };
        var apiClient = new OrderPulseApiClient(new ResilientHttpRequester(httpClient, _masker));
        var openApiValidator = new OpenApiContractValidator(apiClient);

        var summary = await openApiValidator.LoadAndVerifyDocumentAsync();
        summary.DiagnosticErrors.Should().BeEmpty();
        summary.Paths.Should().Contain("/health");

        var validResp = new QaHttpResponse(
            HttpStatusCode.OK,
            "{\"status\":\"healthy\",\"postgres\":\"healthy\"}",
            new Dictionary<string, IReadOnlyList<string>>(),
            5);

        await openApiValidator.ValidateResponseAgainstOpenApiAsync("/health", HttpMethod.Get, validResp);

        var invalidResp = new QaHttpResponse(
            HttpStatusCode.OK,
            "{\"status\":12345}",
            new Dictionary<string, IReadOnlyList<string>>(),
            5);

        var act = async () => await openApiValidator.ValidateResponseAgainstOpenApiAsync("/health", HttpMethod.Get, invalidResp);
        await act.Should().ThrowAsync<ContractValidationException>();
    }

    [Fact]
    public async Task GetRequest_RetriesOnHttpClientTimeout_AndSucceeds()
    {
        var attempts = 0;
        using var handler = new DelegateHttpMessageHandler((_, _) =>
        {
            attempts++;
            if (attempts == 1)
            {
                throw new TaskCanceledException("Simulated timeout on first GET attempt.");
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"status\":\"ok\"}", Encoding.UTF8, "application/json")
            });
        });

        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://stub.local") };
        var requester = new ResilientHttpRequester(httpClient, _masker, maxRetries: 2, initialBackoffMs: 10);

        var resp = await requester.SendAsync(
            () => new HttpRequestMessage(HttpMethod.Get, "/api/v1/timeout-retry"),
            new[] { HttpStatusCode.OK });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        attempts.Should().Be(2);
    }

    [Fact]
    public async Task ExhaustedNetworkRetries_MasksMessage_AndOmitsRawInnerException()
    {
        using var handler = new DelegateHttpMessageHandler((_, _) =>
            throw new HttpRequestException("Upstream socket error with TopSecretLeakValue!77"));

        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://stub.local") };
        var requester = new ResilientHttpRequester(httpClient, _masker, maxRetries: 1, initialBackoffMs: 10);

        var act = async () => await requester.SendAsync(
            () => new HttpRequestMessage(HttpMethod.Get, "/api/v1/broken"));

        var ex = await act.Should().ThrowAsync<HttpRequestException>();
        ex.Which.Message.Should().NotContain("TopSecretLeakValue!77");
        ex.Which.Message.Should().Contain(SecretMasker.MaskPlaceholder);
        ex.Which.InnerException.Should().BeNull("raw unmasked inner exceptions must not leak into xUnit/Allure traces");
    }

    [Fact]
    public async Task RequestFactory_IsCalledOncePerAttempt()
    {
        var requests = 0;
        using var handler = new DelegateHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var httpClient = new HttpClient(handler);
        var requester = new ResilientHttpRequester(httpClient, _masker);

        await requester.SendAsync(() =>
        {
            requests++;
            return new HttpRequestMessage(HttpMethod.Get, "http://stub.local/orders");
        });

        requests.Should().Be(1);
    }

    [Fact]
    public async Task Retry_RejectsChangedIdempotencyKeyBeforeSending()
    {
        var sent = 0;
        using var handler = new DelegateHttpMessageHandler((_, _) =>
        {
            sent++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });
        using var httpClient = new HttpClient(handler);
        var requester = new ResilientHttpRequester(httpClient, _masker, maxRetries: 1, initialBackoffMs: 10);

        var send = () => requester.SendAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "http://stub.local/orders");
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return request;
        });

        await send.Should().ThrowAsync<InvalidOperationException>();
        sent.Should().Be(1);
    }

    public void Dispose()
    {
        _server.Stop();
        _server.Dispose();
    }

    private sealed class DelegateHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public DelegateHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _handler(request, cancellationToken);
    }
}
