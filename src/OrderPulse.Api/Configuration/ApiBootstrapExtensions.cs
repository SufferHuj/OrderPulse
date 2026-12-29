using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using OrderPulse.Api.Data.Entities;
using OrderPulse.Api.Endpoints;
using OrderPulse.Api.Errors;
using OrderPulse.Fulfillment.Contracts;

namespace OrderPulse.Api.Configuration;

public static class ApiBootstrapExtensions
{
    public static IServiceCollection AddOrderPulseAuthenticationAndSwagger(
        this IServiceCollection services,
        JwtOptions jwtOptions)
    {
        var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(
            string.IsNullOrWhiteSpace(jwtOptions.SecretKey)
                ? "fallback-non-prod-key-minimum-32-bytes-length!"
                : jwtOptions.SecretKey));

        services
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
                        if (!string.IsNullOrEmpty(accessToken) &&
                            context.HttpContext.Request.Path.StartsWithSegments("/hubs/orders"))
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
                        await WriteProblemAsync(
                            context.HttpContext,
                            StatusCodes.Status401Unauthorized,
                            "UNAUTHORIZED",
                            "Unauthorized",
                            "A valid Bearer access token is required.");
                    },
                    OnForbidden = async context =>
                    {
                        if (IsGrpcRequest(context.HttpContext))
                        {
                            return;
                        }

                        await WriteProblemAsync(
                            context.HttpContext,
                            StatusCodes.Status403Forbidden,
                            "FORBIDDEN",
                            "Forbidden",
                            "Insufficient role permissions for this resource.");
                    }
                };
            });

        services.AddAuthorizationBuilder()
            .AddPolicy(ApiEndpoints.AdminOnlyPolicy, policy =>
                policy.RequireAssertion(ctx => HasAnyRole(ctx.User, UserRoles.Admin)))
            .AddPolicy(ApiEndpoints.OperatorOrAdminPolicy, policy =>
                policy.RequireAssertion(ctx => HasAnyRole(ctx.User, UserRoles.Operator, UserRoles.Admin)));

        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(c =>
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
                Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
            };

            c.AddSecurityDefinition("Bearer", bearerScheme);
            c.AddSecurityRequirement(new OpenApiSecurityRequirement
            {
                [bearerScheme] = Array.Empty<string>()
            });
        });

        return services;
    }

    public static void UseOrderPulseExceptionHandler(this WebApplication app)
    {
        app.UseExceptionHandler(errApp =>
        {
            errApp.Run(async context =>
            {
                var ex = context.Features.Get<IExceptionHandlerFeature>()?.Error;
                var (statusCode, errorCode, title, detail) = ex switch
                {
                    DomainException domainEx => (domainEx.StatusCode, domainEx.ErrorCode, domainEx.Title, domainEx.Message),
                    Microsoft.AspNetCore.Http.BadHttpRequestException badReqEx => (
                        StatusCodes.Status400BadRequest,
                        "INVALID_REQUEST_PAYLOAD",
                        "Bad Request",
                        badReqEx.Message),
                    _ => (
                        StatusCodes.Status500InternalServerError,
                        "INTERNAL_SERVER_ERROR",
                        "Internal Server Error",
                        "An unexpected server error occurred.")
                };

                await WriteProblemAsync(context, statusCode, errorCode, title, detail);
            });
        });
    }

    private static Task WriteProblemAsync(
        HttpContext context,
        int statusCode,
        string errorCode,
        string title,
        string detail)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/problem+json";
        var problem = ProblemDetailsHelper.Create(context, statusCode, errorCode, title, detail);
        return context.Response.WriteAsync(JsonSerializer.Serialize(problem, OrderPulseJson.SerializerOptions));
    }

    private static bool HasAnyRole(ClaimsPrincipal user, params string[] allowedRoles)
    {
        var role = user.FindFirstValue(ClaimTypes.Role) ?? user.FindFirstValue("role");
        return !string.IsNullOrWhiteSpace(role) && allowedRoles.Contains(role, StringComparer.Ordinal);
    }

    private static bool IsGrpcRequest(HttpContext context) =>
        context.Request.ContentType?.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase) == true;
}
