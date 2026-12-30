using System.Security.Claims;
using System.Text.Json;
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
                IAuthService authService,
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
                IAuthService authService,
                CancellationToken ct) => Results.Ok(await authService.LoginAsync(request, ct)))
            .Produces<AuthTokensResponse>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
            .AllowAnonymous();

        auth.MapPost("/refresh", async (
                [FromBody] RefreshTokenRequest request,
                IAuthService authService,
                CancellationToken ct) => Results.Ok(await authService.RefreshAsync(request, ct)))
            .Produces<AuthTokensResponse>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
            .AllowAnonymous();

        auth.MapPost("/logout", async (
                HttpContext httpContext,
                IAuthService authService,
                CancellationToken ct) =>
            {
                var userId = EndpointSecurityHelpers.GetRequiredUserId(httpContext.User);
                var body = await TryReadOptionalLogoutBodyAsync(httpContext.Request, ct);

                await authService.LogoutAsync(userId, body?.RefreshToken, ct);
                return Results.NoContent();
            })
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
            .RequireAuthorization();

        auth.MapGet("/me", async (
                ClaimsPrincipal principal,
                IAuthService authService,
                CancellationToken ct) =>
            {
                var userId = EndpointSecurityHelpers.GetRequiredUserId(principal);
                return Results.Ok(await authService.GetMeAsync(userId, ct));
            })
            .Produces<UserProfileResponse>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
            .RequireAuthorization();
    }

    private static async Task<LogoutRequest?> TryReadOptionalLogoutBodyAsync(HttpRequest request, CancellationToken ct)
    {
        var hasExplicitBody = request.ContentLength is > 0;
        var hasChunkedJsonBody = request.ContentLength is null && request.HasJsonContentType();
        if (!hasExplicitBody && !hasChunkedJsonBody)
        {
            return null;
        }

        try
        {
            return await request.ReadFromJsonAsync<LogoutRequest>(OrderPulseJson.SerializerOptions, ct);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
