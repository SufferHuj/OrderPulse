using System.Net.Mail;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OrderPulse.Api.Data;
using OrderPulse.Api.Data.Entities;
using OrderPulse.Api.Dtos;
using OrderPulse.Api.Errors;
using OrderPulse.Api.Security;
using OrderPulse.Fulfillment.Contracts;

namespace OrderPulse.Api.Services;

public sealed class AuthService : IAuthService
{
    private readonly OrderPulseDbContext _db;
    private readonly IPasswordHasher _passwordHasher;
    private readonly IJwtTokenService _jwtService;
    private readonly TimeProvider _timeProvider;
    private readonly Lazy<Task<string>> _dummyPasswordHash;

    public AuthService(
        OrderPulseDbContext db,
        IPasswordHasher passwordHasher,
        IJwtTokenService jwtService,
        TimeProvider? timeProvider = null)
    {
        _db = db;
        _passwordHasher = passwordHasher;
        _jwtService = jwtService;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _dummyPasswordHash = new Lazy<Task<string>>(() => _passwordHasher.HashPasswordAsync("orderpulse-timing-guard-placeholder"));
    }

    public async Task<UserProfileResponse> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken = default)
    {
        var email = NormalizeAndValidateEmail(request.Email);
        ValidatePassword(request.Password);

        var exists = await _db.Users.AnyAsync(u => u.Email == email, cancellationToken);
        if (exists)
        {
            throw DomainException.Conflict("EMAIL_ALREADY_EXISTS", $"A user with email '{email}' already exists.");
        }

        var passwordHash = await _passwordHasher.HashPasswordAsync(request.Password);
        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = email,
            PasswordHash = passwordHash,
            Role = UserRoles.Customer,
            IsActive = true,
            CreatedAt = _timeProvider.GetUtcNow()
        };

        _db.Users.Add(user);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg && pg.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw DomainException.Conflict("EMAIL_ALREADY_EXISTS", $"A user with email '{email}' already exists.");
        }

        return MapUser(user);
    }

    public async Task<AuthTokensResponse> LoginAsync(LoginRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrEmpty(request.Password))
        {
            throw DomainException.Unauthorized("INVALID_CREDENTIALS", "Invalid email or password.");
        }

        var email = request.Email.Trim().ToLowerInvariant();
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == email, cancellationToken);
        if (user is null || !user.IsActive)
        {
            var dummyHash = await _dummyPasswordHash.Value;
            _ = await _passwordHasher.VerifyPasswordAsync(request.Password, dummyHash);
            throw DomainException.Unauthorized("INVALID_CREDENTIALS", "Invalid email or password.");
        }

        var valid = await _passwordHasher.VerifyPasswordAsync(request.Password, user.PasswordHash);
        if (!valid)
        {
            throw DomainException.Unauthorized("INVALID_CREDENTIALS", "Invalid email or password.");
        }

        var now = _timeProvider.GetUtcNow();
        var generated = _jwtService.IssueTokenPair(user.Id, user.Email, user.Role, now);

        _db.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = generated.RefreshTokenHash,
            FamilyId = Guid.NewGuid(),
            ExpiresAt = generated.RefreshExpiresAt,
            CreatedAt = now
        });

        await _db.SaveChangesAsync(cancellationToken);

        return new AuthTokensResponse(
            generated.AccessToken,
            generated.RefreshToken,
            "Bearer",
            generated.ExpiresInSeconds,
            MapUser(user));
    }

    public async Task<AuthTokensResponse> RefreshAsync(RefreshTokenRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshToken))
        {
            throw DomainException.Unauthorized("INVALID_REFRESH_TOKEN", "Refresh token is required.");
        }

        var tokenHash = JwtTokenService.HashRefreshToken(request.RefreshToken);
        var now = _timeProvider.GetUtcNow();

        await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);

        var storedToken = await _db.RefreshTokens
            .FromSqlInterpolated($"SELECT * FROM refresh_tokens WHERE token_hash = {tokenHash} FOR UPDATE")
            .FirstOrDefaultAsync(cancellationToken);

        if (storedToken is null)
        {
            await tx.RollbackAsync(cancellationToken);
            throw DomainException.Unauthorized("INVALID_REFRESH_TOKEN", "Refresh token is invalid.");
        }

        if (storedToken.RevokedAt is not null)
        {
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE refresh_tokens SET revoked_at = {now} WHERE family_id = {storedToken.FamilyId} AND revoked_at IS NULL",
                cancellationToken);

            await tx.CommitAsync(cancellationToken);
            throw DomainException.Unauthorized(
                "REFRESH_TOKEN_REUSED",
                "Refresh token reuse detected; the entire token family has been revoked.");
        }

        if (storedToken.ExpiresAt <= now)
        {
            storedToken.RevokedAt = now;
            await _db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            throw DomainException.Unauthorized("REFRESH_TOKEN_EXPIRED", "Refresh token has expired.");
        }

        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == storedToken.UserId, cancellationToken);
        if (user is null || !user.IsActive)
        {
            storedToken.RevokedAt = now;
            await _db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            throw DomainException.Unauthorized("USER_INACTIVE", "User account is inactive.");
        }

        var generated = _jwtService.IssueTokenPair(user.Id, user.Email, user.Role, now);
        storedToken.RevokedAt = now;
        storedToken.ReplacedByHash = generated.RefreshTokenHash;

        _db.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = generated.RefreshTokenHash,
            FamilyId = storedToken.FamilyId,
            ExpiresAt = generated.RefreshExpiresAt,
            CreatedAt = now
        });

        await _db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        return new AuthTokensResponse(
            generated.AccessToken,
            generated.RefreshToken,
            "Bearer",
            generated.ExpiresInSeconds,
            MapUser(user));
    }

    public async Task LogoutAsync(Guid userId, string? rawRefreshToken, CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        if (!string.IsNullOrWhiteSpace(rawRefreshToken))
        {
            var tokenHash = JwtTokenService.HashRefreshToken(rawRefreshToken);
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE refresh_tokens SET revoked_at = {now} WHERE user_id = {userId} AND token_hash = {tokenHash} AND revoked_at IS NULL",
                cancellationToken);
            return;
        }

        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE refresh_tokens SET revoked_at = {now} WHERE user_id = {userId} AND revoked_at IS NULL",
            cancellationToken);
    }

    public async Task<UserProfileResponse> GetMeAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, cancellationToken)
            ?? throw DomainException.NotFound("USER_NOT_FOUND", "Current user not found.");

        return MapUser(user);
    }

    public static UserProfileResponse MapUser(User user) =>
        new(user.Id, user.Email, user.Role, user.IsActive, user.CreatedAt);

    private static string NormalizeAndValidateEmail(string? rawEmail)
    {
        if (string.IsNullOrWhiteSpace(rawEmail))
        {
            throw DomainException.Unprocessable("VALIDATION_ERROR", "Email is required.");
        }

        var trimmed = rawEmail.Trim().ToLowerInvariant();
        if (trimmed.Length > 255 || !MailAddress.TryCreate(trimmed, out var parsed) || parsed.Address != trimmed || !trimmed.Contains('.'))
        {
            throw DomainException.Unprocessable("VALIDATION_ERROR", "Email format is invalid.");
        }

        return trimmed;
    }

    private static void ValidatePassword(string? password)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 8 || password.Length > 128)
        {
            throw DomainException.Unprocessable("VALIDATION_ERROR", "Password must be between 8 and 128 characters.");
        }
    }
}
