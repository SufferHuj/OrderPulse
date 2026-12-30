using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OrderPulse.Api.Configuration;

namespace OrderPulse.Api.Security;

public interface IPasswordHasher
{
    Task<string> HashPasswordAsync(string password);
    Task<bool> VerifyPasswordAsync(string password, string passwordHash);
}

public sealed class BcryptPasswordHasher : IPasswordHasher
{
    private readonly IOptions<SecurityOptions> _options;

    public BcryptPasswordHasher(IOptions<SecurityOptions> options)
    {
        _options = options;
    }

    public Task<string> HashPasswordAsync(string password)
    {
        var workFactor = Math.Clamp(_options.Value.BcryptWorkFactor, 4, 15);
        return Task.Run(() => BCrypt.Net.BCrypt.HashPassword(password, workFactor));
    }

    public Task<bool> VerifyPasswordAsync(string password, string passwordHash)
    {
        return Task.Run(() => BCrypt.Net.BCrypt.Verify(password, passwordHash));
    }
}

public sealed record GeneratedTokens(
    string AccessToken,
    string RefreshToken,
    string RefreshTokenHash,
    int ExpiresInSeconds,
    DateTimeOffset RefreshExpiresAt);

public interface IJwtTokenService
{
    GeneratedTokens IssueTokenPair(Guid userId, string email, string role, DateTimeOffset nowUtc);
}

public sealed class JwtTokenService : IJwtTokenService
{
    private readonly IOptions<JwtOptions> _options;

    public JwtTokenService(IOptions<JwtOptions> options)
    {
        _options = options;
    }

    public GeneratedTokens IssueTokenPair(Guid userId, string email, string role, DateTimeOffset nowUtc)
    {
        var opts = _options.Value;
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(opts.SecretKey));
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var expiresAt = nowUtc.AddMinutes(Math.Max(1, opts.AccessTokenMinutes));

        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, userId.ToString("D")),
            new Claim(JwtRegisteredClaimNames.Email, email),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("D")),
            new Claim(ClaimTypes.NameIdentifier, userId.ToString("D")),
            new Claim(ClaimTypes.Email, email),
            new Claim(ClaimTypes.Role, role),
            new Claim("role", role)
        };

        var token = new JwtSecurityToken(
            issuer: opts.Issuer,
            audience: opts.Audience,
            claims: claims,
            notBefore: nowUtc.UtcDateTime,
            expires: expiresAt.UtcDateTime,
            signingCredentials: credentials);

        var accessToken = new JwtSecurityTokenHandler().WriteToken(token);
        var rawRefreshBytes = RandomNumberGenerator.GetBytes(32);
        var refreshToken = Base64UrlEncoder.Encode(rawRefreshBytes);
        var refreshTokenHash = HashRefreshToken(refreshToken);
        var refreshExpiresAt = nowUtc.AddDays(Math.Max(1, opts.RefreshTokenDays));

        return new GeneratedTokens(
            accessToken,
            refreshToken,
            refreshTokenHash,
            (int)(expiresAt - nowUtc).TotalSeconds,
            refreshExpiresAt);
    }

    public static string HashRefreshToken(string rawRefreshToken)
    {
        var bytes = Encoding.UTF8.GetBytes(rawRefreshToken.Trim());
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
