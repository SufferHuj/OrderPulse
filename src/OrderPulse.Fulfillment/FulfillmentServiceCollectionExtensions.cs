using Microsoft.Extensions.DependencyInjection;
using OrderPulse.Fulfillment.Processing;
using OrderPulse.Fulfillment.Realtime;
using OrderPulse.Fulfillment.Webhooks;

namespace OrderPulse.Fulfillment;

public static class FulfillmentServiceCollectionExtensions
{
    public static IServiceCollection AddFulfillmentCore(this IServiceCollection services, string connectionString)
    {
        services.AddSingleton(new FulfillmentDataSource(connectionString));
        services.AddSingleton<FulfillmentTransactionProcessor>();
        services.AddSingleton<IOutboxWakeupSignal, OutboxWakeupSignal>();
        services.AddHttpClient<IWebhookDispatcher, WebhookDispatcher>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(5);
        });
        return services;
    }

    public static IServiceCollection AddHttpInternalRealtimeNotifier(this IServiceCollection services)
    {
        services.AddHttpClient<IOrderRealtimeNotifier, HttpInternalOrderRealtimeNotifier>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(5);
        });
        return services;
    }
}
