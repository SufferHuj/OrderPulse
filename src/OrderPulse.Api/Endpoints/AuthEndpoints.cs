using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using OrderPulse.Api.Dtos;
using OrderPulse.Api.Services;
using OrderPulse.Fulfillment.Contracts;

namespace OrderPulse.Api.Endpoints;

internal static class AuthEndpoints
{
    public static void MapAuthEndpoints(this RouteGroupBuilder v1)
    {
        var auth = v1.MapGroup("/auth").WithTags("Auth");

        auth.MapPost("/register", async (
                [FromBody] RegisterRequest request,
                AuthService authService,
                CancellationToken ct) =>
            {
                var created = await authService.RegisterAsync(request, ct);
                return Results.Created("/api/v1/auth/me", created);
            })
            .Produces<UserProfileResponse>(StatusCodes.Status201Created)
            .Produces<ProblemDetails>(StatusCodes.Status409Conflict)
            .Produces<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)
            .AllowAnonymous();

        auth.MapPost("/login", async (
                [FromBody] LoginRequest request,
                AuthService authService,
                CancellationToken ct) => Results.Ok(await authService.LoginAsync(request, ct)))
            .Produces<AuthTokensResponse>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
            .AllowAnonymous();

        auth.MapPost("/refresh", async (
                [FromBody] RefreshTokenRequest request,
                AuthService authService,
                CancellationToken ct) => Results.Ok(await authService.RefreshAsync(request, ct)))
            .Produces<AuthTokensResponse>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
            .AllowAnonymous();

        auth.MapPost("/logout", async (
                HttpContext httpContext,
                AuthService authService,
                CancellationToken ct) =>
            {
                var userId = EndpointSecurityHelpers.GetRequiredUserId(httpContext.User);
                LogoutRequest? body = null;
                if (httpContext.Request.ContentLength is > 0)
                {
                    body = await httpContext.Request.ReadFromJsonAsync<LogoutRequest>(OrderPulseJson.SerializerOptions, ct);
                }

                await authService.LogoutAsync(userId, body?.RefreshToken, ct);
                return Results.NoContent();
            })
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
            .RequireAuthorization();

        auth.MapGet("/me", async (
                ClaimsPrincipal principal,
                AuthService authService,
                CancellationToken ct) =>
            {
                var userId = EndpointSecurityHelpers.GetRequiredUserId(principal);
                return Results.Ok(await authService.GetMeAsync(userId, ct));
            })
            .Produces<UserProfileResponse>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
            .RequireAuthorization();
    }
}
