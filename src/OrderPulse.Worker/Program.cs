using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrderPulse.Fulfillment;
using OrderPulse.Fulfillment.Options;
using OrderPulse.Fulfillment.Processing;

var builder = Host.CreateApplicationBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres must be configured for OrderPulse.Worker.");

builder.Services.Configure<RabbitMqOptions>(builder.Configuration.GetSection(RabbitMqOptions.SectionName));
builder.Services.Configure<WebhookOptions>(builder.Configuration.GetSection(WebhookOptions.SectionName));
builder.Services.Configure<FulfillmentOptions>(options =>
{
    builder.Configuration.GetSection(FulfillmentOptions.SectionName).Bind(options);
    if (string.IsNullOrWhiteSpace(options.InternalApiSecret))
    {
        options.InternalApiSecret = builder.Configuration["Security:InternalApiSecret"] ?? string.Empty;
    }
});

builder.Services.AddFulfillmentCore(connectionString);
builder.Services.AddHttpInternalRealtimeNotifier();
builder.Services.AddHostedService<OutboxPublisherHostedService>();
builder.Services.AddHostedService<FulfillmentConsumerHostedService>();

using var host = builder.Build();
await host.RunAsync();
