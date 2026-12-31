using System.Net;
using FluentAssertions;
using OrderPulse.QaFramework.Contracts;
using OrderPulse.QaFramework.Http;
using OrderPulse.TestHarness;
using Xunit;

namespace OrderPulse.Tests.Concurrency;

[Collection(OrderPulseEnvironmentFixture.CollectionName)]
public sealed class OrderConcurrencyAndRaceTests
{
    private readonly OrderPulseEnvironmentFixture _env;

    public OrderConcurrencyAndRaceTests(OrderPulseEnvironmentFixture env)
    {
        _env = env;
    }

    [Fact]
    public async Task OversellRace_TwentyParallelOrdersOnThreeAvailableItems_AllowsExactlyThreeAndPreservesConservation()
    {
        var gen = _env.CreateDataGenerator(nameof(OversellRace_TwentyParallelOrdersOnThreeAvailableItems_AllowsExactlyThreeAndPreservesConservation));
        var adminClient = _env.CreateApiClient().WithToken((await _env.LoginAsAdminAsync()).AccessToken);
        var (_, _, customerClient) = await _env.RegisterAndLoginCustomerAsync("race-oversell");

        var product = await adminClient.CreateProductAsync(gen.NextProduct("RUB", initialStock: 3, fixedPrice: 1000.00m));

        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 20).Select(async _ =>
        {
            await startGate.Task;
            return await customerClient.RawAsync(
                HttpMethod.Post,
                "/api/v1/orders",
                $$"""{"items":[{"product_id":"{{product.Id:D}}","quantity":1}],"auto_fulfill":false}""");
        }).ToArray();

        startGate.SetResult();
        var responses = await Task.WhenAll(tasks);

        responses.Count(r => r.StatusCode == HttpStatusCode.Created).Should().Be(3);
        responses.Count(r => r.StatusCode == HttpStatusCode.Conflict).Should().Be(17);

        var stock = await _env.DbVerifier.AssertProductConservationAsync(product.Id);
        stock.StockTotal.Should().Be(3);
        stock.StockAvailable.Should().Be(0);
        stock.StockReserved.Should().Be(3);
        stock.ActiveReservationsSum.Should().Be(3);
    }

    [Fact]
    public async Task IdempotencyRace_TwentyParallelRequestsWithSameIdempotencyKey_CreatesSingleOrderAndReservesOnce()
    {
        var gen = _env.CreateDataGenerator(nameof(IdempotencyRace_TwentyParallelRequestsWithSameIdempotencyKey_CreatesSingleOrderAndReservesOnce));
        var adminClient = _env.CreateApiClient().WithToken((await _env.LoginAsAdminAsync()).AccessToken);
        var (customer, _, customerClient) = await _env.RegisterAndLoginCustomerAsync("race-idempotency");

        var product = await adminClient.CreateProductAsync(gen.NextProduct("USD", initialStock: 40, fixedPrice: 50.00m));
        var sharedIdemKey = gen.NextIdempotencyKey("race-idem");
        var orderReq = new QaCreateOrderRequest(
            new[] { new QaCreateOrderItemRequest(product.Id, 2) },
            AutoFulfill: false);

        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 20).Select(async _ =>
        {
            await startGate.Task;
            return await customerClient.CreateOrderAsync(orderReq, sharedIdemKey);
        }).ToArray();

        startGate.SetResult();
        var outcomes = await Task.WhenAll(tasks);

        var distinctOrderIds = outcomes.Select(o => o.Order.Id).Distinct().ToList();
        distinctOrderIds.Should().HaveCount(1, "all 20 concurrent idempotent requests must return the exact same order");

        outcomes.Count(o => o.Raw.StatusCode == HttpStatusCode.Created).Should().Be(1);
        outcomes.Count(o => o.Raw.StatusCode == HttpStatusCode.OK && o.Raw.GetHeader("X-Idempotent-Replay") == "true").Should().Be(19);

        var countInDb = await _env.DbVerifier.CountOrdersByIdempotencyKeyAsync(customer.Id, sharedIdemKey);
        countInDb.Should().Be(1);

        var stock = await _env.DbVerifier.AssertProductConservationAsync(product.Id);
        stock.StockAvailable.Should().Be(38);
        stock.StockReserved.Should().Be(2);
    }

    [Fact]
    public async Task MultiSkuAntiDeadlock_TwentyFourOpposingOrders_CompletesWithZeroDeadlocksAndExactConservation()
    {
        var gen = _env.CreateDataGenerator(nameof(MultiSkuAntiDeadlock_TwentyFourOpposingOrders_CompletesWithZeroDeadlocksAndExactConservation));
        var adminClient = _env.CreateApiClient().WithToken((await _env.LoginAsAdminAsync()).AccessToken);
        var (_, _, customerClient) = await _env.RegisterAndLoginCustomerAsync("race-deadlock");

        var skuA = await adminClient.CreateProductAsync(gen.NextProduct("EUR", initialStock: 50, fixedPrice: 120.00m));
        var skuB = await adminClient.CreateProductAsync(gen.NextProduct("EUR", initialStock: 50, fixedPrice: 80.00m));

        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 24).Select(async idx =>
        {
            var items = (idx % 2 == 0)
                ? new[] { new QaCreateOrderItemRequest(skuA.Id, 1), new QaCreateOrderItemRequest(skuB.Id, 1) }
                : new[] { new QaCreateOrderItemRequest(skuB.Id, 1), new QaCreateOrderItemRequest(skuA.Id, 1) };

            await startGate.Task;
            return await customerClient.CreateOrderAsync(new QaCreateOrderRequest(items, AutoFulfill: false));
        }).ToArray();

        startGate.SetResult();
        var results = await Task.WhenAll(tasks);

        results.Should().HaveCount(24);
        results.All(r => r.Raw.StatusCode == HttpStatusCode.Created).Should().BeTrue("canonical UUID lock ordering must prevent deadlocks");

        var stockA = await _env.DbVerifier.AssertProductConservationAsync(skuA.Id);
        var stockB = await _env.DbVerifier.AssertProductConservationAsync(skuB.Id);
        stockA.StockAvailable.Should().Be(26);
        stockA.StockReserved.Should().Be(24);
        stockB.StockAvailable.Should().Be(26);
        stockB.StockReserved.Should().Be(24);
    }

    [Fact]
    public async Task CancelVsShipRace_SimultaneousCancelAndAdvanceToShipped_AllowsExactlyOneWinnerAndConsistentStock()
    {
        var gen = _env.CreateDataGenerator(nameof(CancelVsShipRace_SimultaneousCancelAndAdvanceToShipped_AllowsExactlyOneWinnerAndConsistentStock));
        var adminClient = _env.CreateApiClient().WithToken((await _env.LoginAsAdminAsync()).AccessToken);
        var operatorClient = _env.CreateApiClient().WithToken((await _env.LoginAsOperatorAsync()).AccessToken);
        var (_, _, customerClient) = await _env.RegisterAndLoginCustomerAsync("race-cancel-ship");

        for (var round = 1; round <= 4; round++)
        {
            var product = await adminClient.CreateProductAsync(gen.NextProduct("RUB", initialStock: 10, fixedPrice: 300.00m));
            var (order, _) = await customerClient.CreateOrderAsync(
                new QaCreateOrderRequest(new[] { new QaCreateOrderItemRequest(product.Id, 3) }, AutoFulfill: false));

            // Move order to Packed so the next Advance transitions Packed -> Shipped while Cancel transitions Packed -> Cancelled
            await operatorClient.AdvanceOrderAsync(order.Id);

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var cancelTask = Task.Run(async () =>
            {
                await gate.Task;
                return await customerClient.RawAsync(HttpMethod.Post, $"/api/v1/orders/{order.Id:D}/cancel");
            });

            var shipTask = Task.Run(async () =>
            {
                await gate.Task;
                return await operatorClient.RawAsync(HttpMethod.Post, $"/api/v1/orders/{order.Id:D}/advance");
            });

            gate.SetResult();
            var pair = await Task.WhenAll(cancelTask, shipTask);

            pair.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(1);
            pair.Count(r => r.StatusCode == HttpStatusCode.Conflict).Should().Be(1);

            var dbOrder = await _env.DbVerifier.GetOrderSnapshotAsync(order.Id);
            var dbStock = await _env.DbVerifier.AssertProductConservationAsync(product.Id);
            dbStock.StockReserved.Should().Be(0);

            if (dbOrder.Status == "Cancelled")
            {
                dbStock.StockTotal.Should().Be(10);
                dbStock.StockAvailable.Should().Be(10);
                dbOrder.ReservationStatuses.Should().AllBe("Released");
            }
            else
            {
                dbOrder.Status.Should().Be("Shipped");
                dbStock.StockTotal.Should().Be(7);
                dbStock.StockAvailable.Should().Be(7);
                dbOrder.ReservationStatuses.Should().AllBe("Committed");
            }
        }
    }

    [Fact]
    public async Task ConcurrentSignalRStream_TenParallelOrders_DeliversAllTenPostCommitEventsVerifiedInPostgres()
    {
        var gen = _env.CreateDataGenerator(nameof(ConcurrentSignalRStream_TenParallelOrders_DeliversAllTenPostCommitEventsVerifiedInPostgres));
        var adminClient = _env.CreateApiClient().WithToken((await _env.LoginAsAdminAsync()).AccessToken);
        var (_, customerTokens, customerClient) = await _env.RegisterAndLoginCustomerAsync("race-signalr");

        var product = await adminClient.CreateProductAsync(gen.NextProduct("RUB", initialStock: 30, fixedPrice: 199.00m));

        await using var signalR = _env.CreateSignalRClient(customerTokens.AccessToken);
        await signalR.StartAsync();

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var createTasks = Enumerable.Range(0, 10).Select(async _ =>
        {
            await gate.Task;
            var (created, _) = await customerClient.CreateOrderAsync(
                new QaCreateOrderRequest(new[] { new QaCreateOrderItemRequest(product.Id, 1) }, AutoFulfill: false));
            return created.Id;
        }).ToArray();

        gate.SetResult();
        var createdOrderIds = await Task.WhenAll(createTasks);

        foreach (var orderId in createdOrderIds)
        {
            var evt = await signalR.WaitForEventAsync<QaOrderCreatedEvent>(
                e => e.OrderId == orderId,
                TimeSpan.FromSeconds(8));

            evt.Status.Should().Be("Reserved");

            // Post-commit guarantee: row must already exist and satisfy total_amount invariant in PostgreSQL.
            var snap = await _env.DbVerifier.AssertOrderTotalMatchesItemsAsync(orderId);
            snap.Status.Should().Be("Reserved");
        }
    }
}
