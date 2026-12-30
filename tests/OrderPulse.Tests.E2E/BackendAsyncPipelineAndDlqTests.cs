using System.Text.Json;
using FluentAssertions;
using OrderPulse.QaFramework.Contracts;
using OrderPulse.QaFramework.Webhooks;
using OrderPulse.TestHarness;
using Xunit;

namespace OrderPulse.Tests.E2E;

[Collection(OrderPulseIntegrationCollection.Name)]
public sealed class BackendAsyncPipelineAndDlqTests
{
    private readonly OrderPulseEnvironmentFixture _env;

    public BackendAsyncPipelineAndDlqTests(OrderPulseEnvironmentFixture env)
    {
        _env = env;
    }

    [Fact]
    public async Task FullAsyncFulfillmentPipeline_AutoFulfillOrder_FlowsThroughOutboxRabbitMqWorkerSignalRWebhooksAndPostgres()
    {
        _env.WebhookMock?.ResetAndConfigureSuccess();

        var gen = _env.CreateDataGenerator(nameof(FullAsyncFulfillmentPipeline_AutoFulfillOrder_FlowsThroughOutboxRabbitMqWorkerSignalRWebhooksAndPostgres));
        var adminTokens = await _env.LoginAsAdminAsync();
        var operatorTokens = await _env.LoginAsOperatorAsync();
        var adminClient = _env.CreateApiClient().WithToken(adminTokens.AccessToken);
        var (_, customerTokens, customerClient) = await _env.RegisterAndLoginCustomerAsync("e2e-async-pipeline");

        var prod1 = await adminClient.CreateProductAsync(gen.NextProduct("RUB", initialStock: 12, fixedPrice: 1500.00m));
        var prod2 = await adminClient.CreateProductAsync(gen.NextProduct("RUB", initialStock: 8, fixedPrice: 500.00m));

        await using var customerHub = _env.CreateSignalRClient(customerTokens.AccessToken);
        await using var operatorHub = _env.CreateSignalRClient(operatorTokens.AccessToken);
        await customerHub.StartAsync();
        await operatorHub.StartAsync();

        var (createdOrder, _) = await customerClient.CreateOrderAsync(
            new QaCreateOrderRequest(
                new[]
                {
                    new QaCreateOrderItemRequest(prod1.Id, 2),
                    new QaCreateOrderItemRequest(prod2.Id, 3)
                },
                AutoFulfill: true),
            idempotencyKey: gen.NextIdempotencyKey("e2e"));

        // 1. Outbox published OrderCreated
        var outboxCreated = await _env.DbVerifier.WaitForOutboxPublishedAsync(createdOrder.Id, "OrderCreated", TimeSpan.FromSeconds(10));
        await _env.DbVerifier.WaitForMessageProcessedAsync(outboxCreated.Id, TimeSpan.FromSeconds(10));

        // 2. SignalR delivered OrderCreated + OrderStatusChanged (Packed -> Shipped) to both Customer and Operator
        await customerHub.WaitForEventAsync<QaOrderCreatedEvent>(e => e.OrderId == createdOrder.Id, TimeSpan.FromSeconds(10));
        await customerHub.WaitForEventAsync<QaOrderStatusChangedEvent>(
            e => e.OrderId == createdOrder.Id && e.NewStatus == "Packed",
            TimeSpan.FromSeconds(10));
        await customerHub.WaitForEventAsync<QaOrderStatusChangedEvent>(
            e => e.OrderId == createdOrder.Id && e.NewStatus == "Shipped",
            TimeSpan.FromSeconds(10));

        await operatorHub.WaitForEventAsync<QaOrderStatusChangedEvent>(
            e => e.OrderId == createdOrder.Id && e.NewStatus == "Shipped",
            TimeSpan.FromSeconds(10));

        // 3. StockUpdated broadcast on shipment
        await customerHub.WaitForEventAsync<QaStockUpdatedEvent>(
            e => e.ProductId == prod1.Id && e.StockTotal == 10 && e.StockReserved == 0,
            TimeSpan.FromSeconds(10));

        // 4. Signed Webhooks delivered to WireMock.Net
        if (_env.WebhookMock is not null)
        {
            var createdHook = await _env.WebhookMock.WaitForWebhookAsync(
                w => w.EventType == "order.created" && w.RawBody.Contains(createdOrder.Id.ToString("D"), StringComparison.OrdinalIgnoreCase),
                TimeSpan.FromSeconds(10));
            WebhookMockServer.VerifyHmacSignature(createdHook, _env.Settings.WebhookSigningSecret).Should().BeTrue();

            var shippedHook = await _env.WebhookMock.WaitForWebhookAsync(
                w => w.EventType == "order.status_changed" &&
                     w.RawBody.Contains(createdOrder.Id.ToString("D"), StringComparison.OrdinalIgnoreCase) &&
                     w.RawBody.Contains("\"Shipped\"", StringComparison.Ordinal),
                TimeSpan.FromSeconds(10));
            WebhookMockServer.VerifyHmacSignature(shippedHook, _env.Settings.WebhookSigningSecret).Should().BeTrue();
        }

        // 5. Direct PostgreSQL verification
        var dbOrder = await _env.DbVerifier.WaitForOrderStatusAsync(createdOrder.Id, "Shipped", TimeSpan.FromSeconds(10));
        dbOrder.TotalAmount.Should().Be(2 * 1500.00m + 3 * 500.00m);
        dbOrder.ReservationStatuses.Should().AllBe("Committed");

        var stock1 = await _env.DbVerifier.AssertProductConservationAsync(prod1.Id);
        stock1.StockTotal.Should().Be(10);
        stock1.StockAvailable.Should().Be(10);
        stock1.StockReserved.Should().Be(0);

        var stock2 = await _env.DbVerifier.AssertProductConservationAsync(prod2.Id);
        stock2.StockTotal.Should().Be(5);
        stock2.StockAvailable.Should().Be(5);
        stock2.StockReserved.Should().Be(0);
    }

    [Fact]
    public async Task IdempotentConsumerAndDlq_DuplicateDeliveryIsIgnored_AndPoisonJsonRoutesToFulfillmentDlq()
    {
        await using var inspector = _env.CreateRabbitMqInspector();
        await inspector.VerifyTopologyExistsAsync();

        var gen = _env.CreateDataGenerator(nameof(IdempotentConsumerAndDlq_DuplicateDeliveryIsIgnored_AndPoisonJsonRoutesToFulfillmentDlq));
        var adminClient = _env.CreateApiClient().WithToken((await _env.LoginAsAdminAsync()).AccessToken);
        var (_, _, customerClient) = await _env.RegisterAndLoginCustomerAsync("e2e-dlq");

        var product = await adminClient.CreateProductAsync(gen.NextProduct("USD", initialStock: 10, fixedPrice: 99.00m));
        var (order, _) = await customerClient.CreateOrderAsync(
            new QaCreateOrderRequest(new[] { new QaCreateOrderItemRequest(product.Id, 1) }, AutoFulfill: false));

        var outbox = await _env.DbVerifier.WaitForOutboxPublishedAsync(order.Id, "OrderCreated", TimeSpan.FromSeconds(10));
        await _env.DbVerifier.WaitForMessageProcessedAsync(outbox.Id, TimeSpan.FromSeconds(10));

        // Wait for the initial post-commit webhook delivery before snapshotting baseline count
        // (processed_messages commits before WebhookDispatcher sends the HTTP POST).
        if (_env.WebhookMock is not null)
        {
            await _env.WebhookMock.WaitForWebhookAsync(
                w => w.DeliveryId == outbox.Id.ToString("D") && w.ResponseStatusCode == 200,
                TimeSpan.FromSeconds(10));
        }

        var webhooksBeforeDuplicate = _env.WebhookMock?.GetCapturedWebhooks()
            .Count(w => w.DeliveryId == outbox.Id.ToString("D")) ?? 0;

        // 1. Re-publish duplicate message with identical MessageId -> consumer must deduplicate via processed_messages
        var syntheticDuplicateJson = JsonSerializer.Serialize(new
        {
            event_id = outbox.Id,
            order_id = order.Id,
            user_id = order.UserId,
            status = "Reserved",
            currency = "USD",
            total_amount = 99.00m,
            auto_fulfill = true, // Even if mutated to true in duplicate, processed_messages must block re-execution!
            correlation_id = "dup-check",
            occurred_at = DateTimeOffset.UtcNow,
            items = Array.Empty<object>()
        });

        await inspector.PublishRawEventAsync("order.created", outbox.Id.ToString("D"), syntheticDuplicateJson);

        // Publish a poison JSON message right after; once poison reaches DLQ, consumer has definitely processed the duplicate ahead of it!
        var poisonMessageId = Guid.NewGuid().ToString("D");
        await inspector.PublishRawEventAsync("order.created", poisonMessageId, "{corrupted-json-payload-not-valid");

        var dlqCaptured = await inspector.WaitForDlqMessageAsync(
            m => m.MessageId == poisonMessageId,
            TimeSpan.FromSeconds(10));

        dlqCaptured.RawBody.Should().Contain("corrupted-json-payload");

        // Verify the duplicate ahead of the poison message did NOT advance the order or trigger another webhook!
        var dbOrder = await _env.DbVerifier.GetOrderSnapshotAsync(order.Id);
        dbOrder.Status.Should().Be("Reserved");

        if (_env.WebhookMock is not null)
        {
            var webhooksAfterDuplicate = _env.WebhookMock.GetCapturedWebhooks()
                .Count(w => w.DeliveryId == outbox.Id.ToString("D"));
            webhooksAfterDuplicate.Should().Be(webhooksBeforeDuplicate);
        }
    }
}
