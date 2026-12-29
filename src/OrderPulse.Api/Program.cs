using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using OrderPulse.Api;
using OrderPulse.Api.Configuration;
using OrderPulse.Api.Data;
using OrderPulse.Api.Data.Entities;
using OrderPulse.Api.Endpoints;
using OrderPulse.Api.Errors;
using OrderPulse.Api.Grpc;
using OrderPulse.Api.Hubs;
using OrderPulse.Api.Security;
using OrderPulse.Api.Services;
using OrderPulse.Fulfillment;
using OrderPulse.Fulfillment.Contracts;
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

            builder.Services.AddDbContext<OrderPulseDbContext>(opts => opts.UseNpgsql(connectionString));

            builder.Services.AddSingleton<IPasswordHasher, BcryptPasswordHasher>();
            builder.Services.AddSingleton<JwtTokenService>();
            builder.Services.AddSingleton<DatabaseStartupInitializer>();

            builder.Services.AddScoped<AuthService>();
            builder.Services.AddScoped<ProductService>();
            builder.Services.AddScoped<OrderService>();

            builder.Services.AddSignalR()
                .AddJsonProtocol(opts =>
                {
                    opts.PayloadSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
                    opts.PayloadSerializerOptions.PropertyNameCaseInsensitive = true;
                });

            builder.Services.AddSingleton<IOrderRealtimeNotifier, InProcessOrderRealtimeNotifier>();
            builder.Services.AddFulfillmentCore(connectionString);
            builder.Services.AddHostedService<OutboxPublisherHostedService>();

            var embeddedConsumer = builder.Configuration.GetValue("Fulfillment:EmbeddedConsumer", false);
            if (embeddedConsumer)
            {
                builder.Services.AddHostedService<FulfillmentConsumerHostedService>();
            }

            builder.Services.AddGrpc();

            var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(
                string.IsNullOrWhiteSpace(jwtOptions.SecretKey)
                    ? "fallback-non-prod-key-minimum-32-bytes-length!"
                    : jwtOptions.SecretKey));

            builder.Services
                .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(opts =>
                {
                    opts.MapInboundClaims = false;
                    opts.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuer = true,
                        ValidIssuer = jwtOptions.Issuer,
                        ValidateAudience = true,
                        ValidAudience = jwtOptions.Audience,
                        ValidateIssuerSigningKey = true,
                        IssuerSigningKey = signingKey,
                        ValidateLifetime = true,
                        ClockSkew = TimeSpan.FromSeconds(15),
                        NameClaimType = "sub",
                        RoleClaimType = "role"
                    };

                    opts.Events = new JwtBearerEvents
                    {
                        OnMessageReceived = context =>
                        {
                            var accessToken = context.Request.Query["access_token"];
                            var path = context.HttpContext.Request.Path;
                            if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs/orders"))
                            {
                                context.Token = accessToken;
                            }

                            return Task.CompletedTask;
                        },
                        OnChallenge = async context =>
                        {
                            if (IsGrpcRequest(context.HttpContext))
                            {
                                return;
                            }

                            context.HandleResponse();
                            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                            context.Response.ContentType = "application/problem+json";
                            var problem = ProblemDetailsHelper.Create(
                                context.HttpContext,
                                StatusCodes.Status401Unauthorized,
                                "UNAUTHORIZED",
                                "Unauthorized",
                                "A valid Bearer access token is required.");
                            await context.Response.WriteAsync(JsonSerializer.Serialize(problem, OrderPulseJson.SerializerOptions));
                        },
                        OnForbidden = async context =>
                        {
                            if (IsGrpcRequest(context.HttpContext))
                            {
                                return;
                            }

                            context.Response.StatusCode = StatusCodes.Status403Forbidden;
                            context.Response.ContentType = "application/problem+json";
                            var problem = ProblemDetailsHelper.Create(
                                context.HttpContext,
                                StatusCodes.Status403Forbidden,
                                "FORBIDDEN",
                                "Forbidden",
                                "Insufficient role permissions for this resource.");
                            await context.Response.WriteAsync(JsonSerializer.Serialize(problem, OrderPulseJson.SerializerOptions));
                        }
                    };
                });

            builder.Services.AddAuthorizationBuilder()
                .AddPolicy(ApiEndpoints.AdminOnlyPolicy, policy =>
                    policy.RequireAssertion(ctx => HasAnyRole(ctx.User, UserRoles.Admin)))
                .AddPolicy(ApiEndpoints.OperatorOrAdminPolicy, policy =>
                    policy.RequireAssertion(ctx => HasAnyRole(ctx.User, UserRoles.Operator, UserRoles.Admin)));

            builder.Services.AddEndpointsApiExplorer();
            builder.Services.AddSwaggerGen(c =>
            {
                c.SwaggerDoc("v1", new OpenApiInfo
                {
                    Title = "OrderPulse API",
                    Version = "v1",
                    Description = "OrderPulse E-Commerce Orders, Inventory Reservation & Async Fulfillment API"
                });

                var bearerScheme = new OpenApiSecurityScheme
                {
                    Name = "Authorization",
                    Description = "JWT Bearer authorization header",
                    In = ParameterLocation.Header,
                    Type = SecuritySchemeType.Http,
                    Scheme = "bearer",
                    BearerFormat = "JWT",
                    Reference = new OpenApiReference
                    {
                        Type = ReferenceType.SecurityScheme,
                        Id = "Bearer"
                    }
                };

                c.AddSecurityDefinition("Bearer", bearerScheme);
                c.AddSecurityRequirement(new OpenApiSecurityRequirement
                {
                    [bearerScheme] = Array.Empty<string>()
                });
            });

            var app = builder.Build();

            app.UseExceptionHandler(errApp =>
            {
                errApp.Run(async context =>
                {
                    var ex = context.Features.Get<IExceptionHandlerFeature>()?.Error;
                    int statusCode;
                    string errorCode;
                    string title;
                    string detail;

                    if (ex is DomainException domainEx)
                    {
                        statusCode = domainEx.StatusCode;
                        errorCode = domainEx.ErrorCode;
                        title = domainEx.Title;
                        detail = domainEx.Message;
                    }
                    else if (ex is Microsoft.AspNetCore.Http.BadHttpRequestException badReqEx)
                    {
                        statusCode = StatusCodes.Status400BadRequest;
                        errorCode = "INVALID_REQUEST_PAYLOAD";
                        title = "Bad Request";
                        detail = badReqEx.Message;
                    }
                    else
                    {
                        statusCode = StatusCodes.Status500InternalServerError;
                        errorCode = "INTERNAL_SERVER_ERROR";
                        title = "Internal Server Error";
                        detail = "An unexpected server error occurred.";
                    }

                    context.Response.StatusCode = statusCode;
                    context.Response.ContentType = "application/problem+json";
                    var problem = ProblemDetailsHelper.Create(context, statusCode, errorCode, title, detail);
                    await context.Response.WriteAsync(JsonSerializer.Serialize(problem, OrderPulseJson.SerializerOptions));
                });
            });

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

        private static bool HasAnyRole(ClaimsPrincipal user, params string[] allowedRoles)
        {
            var role = user.FindFirstValue(ClaimTypes.Role) ?? user.FindFirstValue("role");
            if (string.IsNullOrWhiteSpace(role))
            {
                return false;
            }

            foreach (var allowed in allowedRoles)
            {
                if (string.Equals(role, allowed, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsGrpcRequest(HttpContext context) =>
            context.Request.ContentType?.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase) == true;
    }
}

public partial class Program
{
}
