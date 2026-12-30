using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OrderPulse.Api;
using OrderPulse.Api.Configuration;
using OrderPulse.Api.Data;
using OrderPulse.Api.Endpoints;
using OrderPulse.Api.Grpc;
using OrderPulse.Api.Hubs;
using OrderPulse.Api.Security;
using OrderPulse.Api.Services;
using OrderPulse.Fulfillment;
using OrderPulse.Fulfillment.Options;
using OrderPulse.Fulfillment.Processing;
using OrderPulse.Fulfillment.Realtime;

var app = OrderPulseAppFactory.CreateApplication(args);
await OrderPulseAppFactory.InitializeDatabaseAsync(app);
await app.RunAsync();

namespace OrderPulse.Api
{
    public static class OrderPulseAppFactory
    {
        public static WebApplication CreateApplication(
            string[] args,
            Action<WebApplicationBuilder>? configureBuilder = null,
            WebApplicationOptions? webApplicationOptions = null)
        {
            var builder = webApplicationOptions is null
                ? WebApplication.CreateBuilder(args)
                : WebApplication.CreateBuilder(webApplicationOptions);
            configureBuilder?.Invoke(builder);

            ConfigureDualPortKestrel(builder);

            var jwtOptions = builder.Configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>() ?? new JwtOptions();
            var securityOptions = builder.Configuration.GetSection(SecurityOptions.SectionName).Get<SecurityOptions>() ?? new SecurityOptions();
            var webhookOptions = builder.Configuration.GetSection(WebhookOptions.SectionName).Get<WebhookOptions>() ?? new WebhookOptions();

            ProductionStartupGuard.Validate(builder.Environment, jwtOptions, securityOptions, webhookOptions);

            builder.Services.Configure<JwtOptions>(builder.Configuration.GetSection(JwtOptions.SectionName));
            builder.Services.Configure<SecurityOptions>(builder.Configuration.GetSection(SecurityOptions.SectionName));
            builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection(DatabaseOptions.SectionName));
            builder.Services.Configure<RabbitMqOptions>(builder.Configuration.GetSection(RabbitMqOptions.SectionName));
            builder.Services.Configure<WebhookOptions>(builder.Configuration.GetSection(WebhookOptions.SectionName));
            builder.Services.Configure<FulfillmentOptions>(builder.Configuration.GetSection(FulfillmentOptions.SectionName));

            builder.Services.ConfigureHttpJsonOptions(opts =>
            {
                opts.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
                opts.SerializerOptions.PropertyNameCaseInsensitive = true;
            });

            builder.Services.Configure<Microsoft.AspNetCore.Mvc.JsonOptions>(opts =>
            {
                opts.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
                opts.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
            });

            var connectionString = builder.Configuration.GetConnectionString("Postgres")
                ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required.");

            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddFulfillmentCore(connectionString);
            builder.Services.AddDbContext<OrderPulseDbContext>((sp, opts) =>
                opts.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>()));

            builder.Services.AddSingleton<IPasswordHasher, BcryptPasswordHasher>();
            builder.Services.AddSingleton<IJwtTokenService, JwtTokenService>();
            builder.Services.AddSingleton<DatabaseStartupInitializer>();

            builder.Services.AddScoped<IAuthService, AuthService>();
            builder.Services.AddScoped<IProductService, ProductService>();
            builder.Services.AddScoped<IOrderService, OrderService>();

            builder.Services.AddSignalR()
                .AddJsonProtocol(opts =>
                {
                    opts.PayloadSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
                    opts.PayloadSerializerOptions.PropertyNameCaseInsensitive = true;
                });

            builder.Services.AddSingleton<IOrderRealtimeNotifier, InProcessOrderRealtimeNotifier>();
            builder.Services.AddHostedService<OutboxPublisherHostedService>();

            if (builder.Configuration.GetValue("Fulfillment:EmbeddedConsumer", false))
            {
                builder.Services.AddHostedService<FulfillmentConsumerHostedService>();
            }

            builder.Services.AddGrpc();
            builder.Services.AddOrderPulseAuthenticationAndSwagger(jwtOptions);

            var app = builder.Build();

            app.UseOrderPulseExceptionHandler();
            app.UseDefaultFiles();
            app.UseStaticFiles();

            app.UseSwagger();
            app.UseSwaggerUI(c =>
            {
                c.SwaggerEndpoint("/swagger/v1/swagger.json", "OrderPulse API v1");
                c.RoutePrefix = "swagger";
            });

            app.UseAuthentication();
            app.UseAuthorization();

            app.MapOrderPulseEndpoints();
            app.MapHub<OrdersHub>("/hubs/orders");
            app.MapGrpcService<InventoryGrpcService>();

            return app;
        }

        public static async Task InitializeDatabaseAsync(WebApplication app, CancellationToken cancellationToken = default)
        {
            var initializer = app.Services.GetRequiredService<DatabaseStartupInitializer>();
            await initializer.InitializeAsync(cancellationToken);
        }

        private static void ConfigureDualPortKestrel(WebApplicationBuilder builder)
        {
            var bindAnyIp = builder.Configuration.GetValue("OrderPulsePorts:BindAnyIp", true);
            var http1Port = builder.Configuration.GetValue("OrderPulsePorts:Http1", 5000);
            var http2Port = builder.Configuration.GetValue("OrderPulsePorts:Http2", 5001);

            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                if (bindAnyIp)
                {
                    kestrel.ListenAnyIP(http1Port, lo => lo.Protocols = HttpProtocols.Http1);
                    kestrel.ListenAnyIP(http2Port, lo => lo.Protocols = HttpProtocols.Http2);
                }
                else
                {
                    kestrel.Listen(IPAddress.Loopback, http1Port, lo => lo.Protocols = HttpProtocols.Http1);
                    kestrel.Listen(IPAddress.Loopback, http2Port, lo => lo.Protocols = HttpProtocols.Http2);
                }
            });
        }
    }
}

public partial class Program
{
}
