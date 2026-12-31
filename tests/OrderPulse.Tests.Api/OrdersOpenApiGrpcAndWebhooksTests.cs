using System.Net;
using FluentAssertions;
using Grpc.Core;
using OrderPulse.QaFramework.Contracts;
using OrderPulse.QaFramework.OpenApi;
using OrderPulse.QaFramework.Webhooks;
using OrderPulse.TestHarness;
using Xunit;

namespace OrderPulse.Tests.Api;

[Collection(OrderPulseEnvironmentFixture.CollectionName)]
public sealed class OrdersOpenApiGrpcAndWebhooksTests
{
    private readonly OrderPulseEnvironmentFixture _env;

    public OrdersOpenApiGrpcAndWebhooksTests(OrderPulseEnvironmentFixture env)
    {
        _env = env;
    }

    [Fact]
    public async Task OrderLifecycle_Idempotency_MixedCurrency422_DuplicateItems422_Advance_AndCancel()
    {
        var gen = _env.CreateDataGenerator(nameof(OrderLifecycle_Idempotency_MixedCurrency422_DuplicateItems422_Advance_AndCancel));
        var adminClient = _env.CreateApiClient().WithToken((await _env.LoginAsAdminAsync()).AccessToken);
        var (_, _, customerClient) = await _env.RegisterAndLoginCustomerAsync("orders-lifecycle");

        var rubProd1 = await adminClient.CreateProductAsync(gen.NextProduct("RUB", initialStock: 10, fixedPrice: 1250.50m));
        var rubProd2 = await adminClient.CreateProductAsync(gen.NextProduct("RUB", initialStock: 10, fixedPrice: 499.25m));
        var usdProd = await adminClient.CreateProductAsync(gen.NextProduct("USD", initialStock: 10, fixedPrice: 25.00m));

        // 1. Mixed currency rejected with 422 MIXED_CURRENCIES
        var (mixedProblem, _) = await customerClient.ExpectProblemAsync(
            HttpMethod.Post,
            "/api/v1/orders",
            new QaCreateOrderRequest(new[]
            {
                new QaCreateOrderItemRequest(rubProd1.Id, 1),
                new QaCreateOrderItemRequest(usdProd.Id, 1)
            }),
            HttpStatusCode.UnprocessableEntity);
        mixedProblem.ErrorCode.Should().Be("MIXED_CURRENCIES");

        // 2. Duplicate product_id rejected with 422 DUPLICATE_ORDER_ITEMS
        var (dupProblem, _) = await customerClient.ExpectProblemAsync(
            HttpMethod.Post,
            "/api/v1/orders",
            new QaCreateOrderRequest(new[]
            {
                new QaCreateOrderItemRequest(rubProd1.Id, 1),
                new QaCreateOrderItemRequest(rubProd1.Id, 2)
            }),
            HttpStatusCode.UnprocessableEntity);
        dupProblem.ErrorCode.Should().Be("DUPLICATE_ORDER_ITEMS");

        // 3. Idempotent order creation (201 Created -> 200 OK replay -> 409 conflict on mutated payload)
        var idemKey = gen.NextIdempotencyKey("api");
        var orderReq = new QaCreateOrderRequest(
            new[]
            {
                new QaCreateOrderItemRequest(rubProd1.Id, 2),
                new QaCreateOrderItemRequest(rubProd2.Id, 4)
            },
            AutoFulfill: false);

        var (createdOrder, createRaw) = await customerClient.CreateOrderAsync(orderReq, idemKey);
        createRaw.StatusCode.Should().Be(HttpStatusCode.Created);
        createdOrder.TotalAmount.Should().Be(2 * 1250.50m + 4 * 499.25m);

        var (replayedOrder, replayRaw) = await customerClient.CreateOrderAsync(orderReq, idemKey);
        replayRaw.StatusCode.Should().Be(HttpStatusCode.OK);
        replayRaw.GetHeader("X-Idempotent-Replay").Should().Be("true");
        replayedOrder.Id.Should().Be(createdOrder.Id);

        // Stock deducted only once
        var dbStock1 = await _env.DbVerifier.AssertProductConservationAsync(rubProd1.Id);
        dbStock1.StockAvailable.Should().Be(8);
        dbStock1.StockReserved.Should().Be(2);

        // Mutated payload with same Idempotency-Key -> 409 IDEMPOTENCY_CONFLICT
        var (idemConflict, _) = await customerClient.ExpectProblemAsync(
            HttpMethod.Post,
            "/api/v1/orders",
            new QaCreateOrderRequest(new[] { new QaCreateOrderItemRequest(rubProd1.Id, 3) }),
            HttpStatusCode.Conflict,
            new Dictionary<string, string> { ["Idempotency-Key"] = idemKey });
        idemConflict.ErrorCode.Should().Be("IDEMPOTENCY_CONFLICT");

        // 4. Manual advance: Reserved -> Packed -> Shipped; subsequent cancel rejected with 409
        var packed = await adminClient.AdvanceOrderAsync(createdOrder.Id);
        packed.Status.Should().Be("Packed");

        var shipped = await adminClient.AdvanceOrderAsync(createdOrder.Id);
        shipped.Status.Should().Be("Shipped");

        var shippedStock = await _env.DbVerifier.AssertProductConservationAsync(rubProd1.Id);
        shippedStock.StockTotal.Should().Be(8);
        shippedStock.StockAvailable.Should().Be(8);
        shippedStock.StockReserved.Should().Be(0);

        var (cancelShippedProblem, _) = await customerClient.ExpectProblemAsync(
            HttpMethod.Post,
            $"/api/v1/orders/{createdOrder.Id:D}/cancel",
            null,
            HttpStatusCode.Conflict);
        cancelShippedProblem.ErrorCode.Should().Be("INVALID_STATE_TRANSITION");

        // 5. Create another order and cancel while Reserved -> stock returned to available
        var (cancellableOrder, _) = await customerClient.CreateOrderAsync(
            new QaCreateOrderRequest(new[] { new QaCreateOrderItemRequest(rubProd2.Id, 3) }, AutoFulfill: false));
        var cancelled = await customerClient.CancelOrderAsync(cancellableOrder.Id);
        cancelled.Status.Should().Be("Cancelled");

        var restoredStock2 = await _env.DbVerifier.AssertProductConservationAsync(rubProd2.Id);
        restoredStock2.StockAvailable.Should().Be(6); // 10 - 4 shipped = 6
        restoredStock2.StockReserved.Should().Be(0);
    }

    [Fact]
    public async Task OpenApiContractValidator_ValidatesSwaggerSpec_Responses_AndBoundaryFuzzingWithout500()
    {
        var anon = _env.CreateApiClient();
        var validator = new OpenApiContractValidator(anon);

        var spec = await validator.LoadAndVerifyDocumentAsync();
        spec.DiagnosticErrors.Should().BeEmpty();
        spec.Paths.Should().Contain("/health");
        spec.Paths.Should().Contain("/api/v1/orders");
        spec.Paths.Should().NotContain(p => p.Contains("internal", StringComparison.OrdinalIgnoreCase));

        var healthRaw = await anon.RawAsync(HttpMethod.Get, "/health", expectedStatuses: new[] { HttpStatusCode.OK });
        await validator.ValidateResponseAgainstOpenApiAsync("/health", HttpMethod.Get, healthRaw);

        var productsRaw = await anon.RawAsync(HttpMethod.Get, "/api/v1/products", expectedStatuses: new[] { HttpStatusCode.OK });
        await validator.ValidateResponseAgainstOpenApiAsync("/api/v1/products", HttpMethod.Get, productsRaw);

        var (_, _, customerClient) = await _env.RegisterAndLoginCustomerAsync("openapi-fuzz");
        await validator.AssertNoServerErrorsOnBoundaryPayloadsAsync(customerClient);
    }

    [Fact]
    public async Task GrpcInventoryService_EnforcesRbac_ReadsStock_AndRejectsNegativeAvailableStock()
    {
        var gen = _env.CreateDataGenerator(nameof(GrpcInventoryService_EnforcesRbac_ReadsStock_AndRejectsNegativeAvailableStock));
        var adminTokens = await _env.LoginAsAdminAsync();
        var operatorTokens = await _env.LoginAsOperatorAsync();
        var (_, customerTokens, _) = await _env.RegisterAndLoginCustomerAsync("grpc-cust");

        var adminRest = _env.CreateApiClient().WithToken(adminTokens.AccessToken);
        var prodA = await adminRest.CreateProductAsync(gen.NextProduct("EUR", initialStock: 4));
        var prodB = await adminRest.CreateProductAsync(gen.NextProduct("EUR", initialStock: 2));

        using var baseGrpc = _env.CreateGrpcClient();
        var customerGrpc = baseGrpc.WithToken(customerTokens.AccessToken);
        var operatorGrpc = baseGrpc.WithToken(operatorTokens.AccessToken);

        // Customer can call GetStock and BatchGetStock
        var stockA = await customerGrpc.GetStockAsync(prodA.Id);
        stockA.Sku.Should().Be(prodA.Sku);
        stockA.StockAvailable.Should().Be(4);

        var batch = await customerGrpc.BatchGetStockAsync(new[] { prodA.Id, prodB.Id });
        batch.Should().HaveCount(2);

        // Customer denied on ListLowStock and AdjustStock (PermissionDenied)
        var lowStockCustomerAct = async () => await customerGrpc.ListLowStockAsync(5);
        (await lowStockCustomerAct.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);

        var adjustCustomerAct = async () => await customerGrpc.AdjustStockAsync(prodA.Id, 10);
        (await adjustCustomerAct.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);

        // Operator can ListLowStock and AdjustStock
        var lowItems = await operatorGrpc.ListLowStockAsync(threshold: 3);
        lowItems.Should().Contain(p => p.Id == prodB.Id);

        var increased = await operatorGrpc.AdjustStockAsync(prodA.Id, delta: 6);
        increased.StockAvailable.Should().Be(10);

        // Attempting to drive stock_available < 0 returns FailedPrecondition
        var negativeAct = async () => await operatorGrpc.AdjustStockAsync(prodA.Id, delta: -25);
        (await negativeAct.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.FailedPrecondition);

        // Unknown product returns NotFound
        var missingAct = async () => await operatorGrpc.GetStockAsync(Guid.NewGuid());
        (await missingAct.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.NotFound);
    }

    [Fact]
    public async Task OutgoingWebhooks_RetryOn503_AndDeliverValidHmacSha256Signature()
    {
        if (_env.WebhookMock is null)
        {
            return; // External SUT mode without embedded WireMock
        }

        var gen = _env.CreateDataGenerator(nameof(OutgoingWebhooks_RetryOn503_AndDeliverValidHmacSha256Signature));
        var adminClient = _env.CreateApiClient().WithToken((await _env.LoginAsAdminAsync()).AccessToken);
        var (_, _, customerClient) = await _env.RegisterAndLoginCustomerAsync("webhook-retry");

        var product = await adminClient.CreateProductAsync(gen.NextProduct("RUB", initialStock: 5));
        _env.WebhookMock.ConfigureFirstCallFailureForEvent("order.created", $"retry-{product.Sku}");

        var (order, _) = await customerClient.CreateOrderAsync(
            new QaCreateOrderRequest(new[] { new QaCreateOrderItemRequest(product.Id, 1) }, AutoFulfill: false));

        var outbox = await _env.DbVerifier.WaitForOutboxPublishedAsync(order.Id, "OrderCreated", TimeSpan.FromSeconds(8));
        await _env.DbVerifier.WaitForMessageProcessedAsync(outbox.Id, TimeSpan.FromSeconds(8));

        var delivered = await _env.WebhookMock.WaitForWebhookAsync(
            w => w.DeliveryId == outbox.Id.ToString("D") && w.ResponseStatusCode == 200,
            TimeSpan.FromSeconds(8));

        var allDeliveriesForMessage = _env.WebhookMock.GetCapturedWebhooks()
            .Where(w => w.DeliveryId == outbox.Id.ToString("D"))
            .ToList();

        allDeliveriesForMessage.Count.Should().BeGreaterThanOrEqualTo(2, "Worker must retry after the initial 503 response");
        allDeliveriesForMessage.Should().Contain(w => w.ResponseStatusCode == 503);
        WebhookMockServer.VerifyHmacSignature(delivered, _env.Settings.WebhookSigningSecret).Should().BeTrue();

        _env.WebhookMock.ResetAndConfigureSuccess();
    }
}
