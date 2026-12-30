using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderPulse.Api.Hubs;
using OrderPulse.Fulfillment.Contracts;
using OrderPulse.Fulfillment.Options;
using OrderPulse.Fulfillment.Realtime;
using OrderPulse.Fulfillment.Webhooks;
using Xunit;

namespace OrderPulse.Api.UnitTests;

public sealed class FulfillmentAndRealtimeResilienceTests
{
    [Fact]
    public async Task WebhookDispatcher_RetriesOnHttpClientTimeout_AndSucceedsOnNextAttempt()
    {
        var attempts = 0;
        using var handler = new StubHttpMessageHandler((_, _) =>
        {
            attempts++;
            if (attempts == 1)
            {
                throw new TaskCanceledException("Simulated HttpClient.Timeout expiration.");
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var httpClient = new HttpClient(handler);
        var options = new StaticOptionsMonitor<WebhookOptions>(new WebhookOptions
        {
            TargetUrl = "http://webhook.local/events",
            SigningSecret = "unit-webhook-secret",
            MaxRetries = 3,
            InitialRetryDelayMs = 10
        });

        var dispatcher = new WebhookDispatcher(httpClient, options, NullLogger<WebhookDispatcher>.Instance);
        await dispatcher.DispatchAsync(MessagingTopology.OrderCreatedRoutingKey, Guid.NewGuid(), "{\"ok\":true}");

        attempts.Should().Be(2);
    }

    [Fact]
    public async Task WebhookDispatcher_ExhaustedTimeoutAttempts_CompletesWithoutThrowing()
    {
        var attempts = 0;
        using var handler = new StubHttpMessageHandler((_, _) =>
        {
            attempts++;
            throw new TaskCanceledException("Simulated repeated HttpClient.Timeout.");
        });

        using var httpClient = new HttpClient(handler);
        var options = new StaticOptionsMonitor<WebhookOptions>(new WebhookOptions
        {
            TargetUrl = "http://webhook.local/events",
            SigningSecret = "unit-webhook-secret",
            MaxRetries = 2,
            InitialRetryDelayMs = 10
        });

        var dispatcher = new WebhookDispatcher(httpClient, options, NullLogger<WebhookDispatcher>.Instance);
        var act = async () => await dispatcher.DispatchAsync(
            MessagingTopology.OrderStatusChangedRoutingKey,
            Guid.NewGuid(),
            "{\"status\":\"Shipped\"}");

        await act.Should().NotThrowAsync();
        attempts.Should().Be(2);
    }

    [Fact]
    public async Task HttpInternalOrderRealtimeNotifier_SwallowsHttpClientTimeout_WithoutPropagating()
    {
        using var handler = new StubHttpMessageHandler((_, _) =>
            throw new TaskCanceledException("Simulated internal bridge timeout."));

        using var httpClient = new HttpClient(handler);
        var options = Options.Create(new FulfillmentOptions
        {
            InternalApiBaseUrl = "http://api.internal:5000",
            InternalApiSecret = "internal-unit-secret"
        });

        var notifier = new HttpInternalOrderRealtimeNotifier(
            httpClient,
            options,
            NullLogger<HttpInternalOrderRealtimeNotifier>.Instance);

        var act = async () => await notifier.NotifyOrderStatusChangedAsync(
            new OrderStatusChangedEventDto(
                Guid.NewGuid(),
                Guid.NewGuid(),
                OrderStatuses.Reserved,
                OrderStatuses.Packed,
                DateTimeOffset.UtcNow));

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task InProcessOrderRealtimeNotifier_SwallowsTransientSignalRException()
    {
        var failingHub = new FailingHubContext();
        var notifier = new InProcessOrderRealtimeNotifier(failingHub, NullLogger<InProcessOrderRealtimeNotifier>.Instance);

        var now = DateTimeOffset.UtcNow;
        var actCreated = async () => await notifier.NotifyOrderCreatedAsync(
            new OrderEventDto(
                Guid.NewGuid(),
                Guid.NewGuid(),
                OrderStatuses.Reserved,
                "RUB",
                100.00m,
                false,
                now,
                now,
                Array.Empty<OrderItemEventDto>()));

        var actStatus = async () => await notifier.NotifyOrderStatusChangedAsync(
            new OrderStatusChangedEventDto(Guid.NewGuid(), Guid.NewGuid(), OrderStatuses.Reserved, OrderStatuses.Packed, now));

        var actStock = async () => await notifier.NotifyStockUpdatedAsync(
            new StockUpdatedEventDto(Guid.NewGuid(), "SKU-1", 10, 8, 2, now));

        await actCreated.Should().NotThrowAsync();
        await actStatus.Should().NotThrowAsync();
        await actStock.Should().NotThrowAsync();
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _responder(request, cancellationToken);
    }

    private sealed class StaticOptionsMonitor<T> : IOptionsMonitor<T>
    {
        public StaticOptionsMonitor(T currentValue)
        {
            CurrentValue = currentValue;
        }

        public T CurrentValue { get; }

        public T Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class FailingHubContext : IHubContext<OrdersHub>
    {
        public IHubClients Clients { get; } = new FailingHubClients();

        public IGroupManager Groups => throw new NotImplementedException();
    }

    private sealed class FailingHubClients : IHubClients
    {
        private static readonly IClientProxy FailingProxy = new FailingClientProxy();

        public IClientProxy All => FailingProxy;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => FailingProxy;
        public IClientProxy Client(string connectionId) => FailingProxy;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => FailingProxy;
        public IClientProxy Group(string groupName) => FailingProxy;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => FailingProxy;
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => FailingProxy;
        public IClientProxy User(string userId) => FailingProxy;
        public IClientProxy Users(IReadOnlyList<string> userIds) => FailingProxy;
    }

    private sealed class FailingClientProxy : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) =>
            Task.FromException(new InvalidOperationException($"Simulated SignalR failure for '{method}'."));
    }
}
