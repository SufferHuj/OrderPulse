using FluentAssertions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OrderPulse.Api.Configuration;
using OrderPulse.Api.Dtos;
using OrderPulse.Api.Errors;
using OrderPulse.Api.Security;
using OrderPulse.Api.Services;
using OrderPulse.Fulfillment.Options;
using OrderPulse.Fulfillment.Security;
using Xunit;

namespace OrderPulse.Api.UnitTests;

public sealed class ProductionStartupGuardAndCryptoTests
{
    [Fact]
    public void ProductionStartupGuard_AllowsDevPlaceholdersInDevelopment()
    {
        var env = new FakeHostEnvironment(Environments.Development);
        var act = () => ProductionStartupGuard.Validate(
            env,
            new JwtOptions { SecretKey = "dev-only-short" },
            new SecurityOptions { BcryptWorkFactor = 4, InternalApiSecret = "dev-only" },
            new WebhookOptions { TargetUrl = "http://localhost/hook", SigningSecret = "" });

        act.Should().NotThrow();
    }

    [Fact]
    public void ProductionStartupGuard_FailsFastOnWeakOrPlaceholderSecretsInProduction()
    {
        var prodEnv = new FakeHostEnvironment(Environments.Production);
        var strongJwt = new JwtOptions { SecretKey = "ProdStrongRandomJwtSigningKey#2026!WithOver32Bytes" };
        var strongSec = new SecurityOptions { BcryptWorkFactor = 11, InternalApiSecret = "ProdInternalRealtimeSecret#2026!" };
        var strongHook = new WebhookOptions { TargetUrl = "https://hooks.example.com/op", SigningSecret = "ProdWebhookHmacKey#2026!" };

        // Valid production config passes
        var validAct = () => ProductionStartupGuard.Validate(prodEnv, strongJwt, strongSec, strongHook);
        validAct.Should().NotThrow();

        // Placeholder JWT fails
        var placeholderJwtAct = () => ProductionStartupGuard.Validate(
            prodEnv,
            new JwtOptions { SecretKey = "dev-only-jwt-signing-key-at-least-32-bytes-long-2026!" },
            strongSec,
            strongHook);
        placeholderJwtAct.Should().Throw<InvalidOperationException>().WithMessage("*Jwt:SecretKey*");

        // Short JWT fails
        var shortJwtAct = () => ProductionStartupGuard.Validate(
            prodEnv,
            new JwtOptions { SecretKey = "too-short-secret" },
            strongSec,
            strongHook);
        shortJwtAct.Should().Throw<InvalidOperationException>().WithMessage("*Jwt:SecretKey*");

        // Weak BCrypt work factor fails
        var weakBcryptAct = () => ProductionStartupGuard.Validate(
            prodEnv,
            strongJwt,
            new SecurityOptions { BcryptWorkFactor = 6, InternalApiSecret = strongSec.InternalApiSecret },
            strongHook);
        weakBcryptAct.Should().Throw<InvalidOperationException>().WithMessage("*BcryptWorkFactor*");

        // Weak internal secret fails
        var weakInternalAct = () => ProductionStartupGuard.Validate(
            prodEnv,
            strongJwt,
            new SecurityOptions { BcryptWorkFactor = 11, InternalApiSecret = "short" },
            strongHook);
        weakInternalAct.Should().Throw<InvalidOperationException>().WithMessage("*InternalApiSecret*");

        // Webhook URL without signing secret fails
        var missingHookSecretAct = () => ProductionStartupGuard.Validate(
            prodEnv,
            strongJwt,
            strongSec,
            new WebhookOptions { TargetUrl = "https://hooks.example.com/op", SigningSecret = "" });
        missingHookSecretAct.Should().Throw<InvalidOperationException>().WithMessage("*SigningSecret*");
    }

    [Fact]
    public async Task SecurityPrimitives_Hmac_Bcrypt_And_Jwt_WorkDeterministically()
    {
        const string body = "{\"event\":\"order.created\",\"order_id\":\"abc\"}";
        const string secret = "hmac-unit-key-2026";
        var signature = HmacSigner.ComputeSignature(body, secret);

        signature.Should().StartWith("sha256=").And.HaveLength(7 + 64);
        HmacSigner.VerifySignature(body, secret, signature).Should().BeTrue();
        HmacSigner.VerifySignature(body + "x", secret, signature).Should().BeFalse();
        HmacSigner.VerifySignature(body, "wrong-key", signature).Should().BeFalse();

        var hasher = new BcryptPasswordHasher(Options.Create(new SecurityOptions { BcryptWorkFactor = 4 }));
        var hash = await hasher.HashPasswordAsync("CorrectHorseBatteryStaple!1");
        (await hasher.VerifyPasswordAsync("CorrectHorseBatteryStaple!1", hash)).Should().BeTrue();
        (await hasher.VerifyPasswordAsync("WrongPassword!1", hash)).Should().BeFalse();

        var jwtSvc = new JwtTokenService(Options.Create(new JwtOptions
        {
            Issuer = "OrderPulse",
            Audience = "OrderPulse.Clients",
            SecretKey = "UnitTestingJwtSecretKeyWith32PlusBytes!",
            AccessTokenMinutes = 15,
            RefreshTokenDays = 7
        }));

        var userId = Guid.NewGuid();
        var pair = jwtSvc.IssueTokenPair(userId, "admin@orderpulse.test", "Admin", DateTimeOffset.UtcNow);
        pair.AccessToken.Should().StartWith("eyJ");
        pair.RefreshToken.Should().NotBeNullOrWhiteSpace();
        pair.RefreshTokenHash.Should().Be(JwtTokenService.HashRefreshToken(pair.RefreshToken));
    }

    [Fact]
    public void OrderRequestHasher_IsOrderIndependent_AndDetectsAutoFulfillAndValidationErrors()
    {
        var prodA = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var prodB = Guid.Parse("22222222-2222-2222-2222-222222222222");

        var reqAB = new CreateOrderRequest(
            new[] { new CreateOrderItemRequest(prodA, 2), new CreateOrderItemRequest(prodB, 3) },
            AutoFulfill: false);
        var reqBA = new CreateOrderRequest(
            new[] { new CreateOrderItemRequest(prodB, 3), new CreateOrderItemRequest(prodA, 2) },
            AutoFulfill: false);
        var reqAuto = new CreateOrderRequest(
            new[] { new CreateOrderItemRequest(prodA, 2), new CreateOrderItemRequest(prodB, 3) },
            AutoFulfill: true);

        var (_, key1, hashAB) = OrderRequestHasher.ValidateAndNormalize(reqAB, "  idem-1  ");
        var (_, _, hashBA) = OrderRequestHasher.ValidateAndNormalize(reqBA, null);
        var (_, _, hashAuto) = OrderRequestHasher.ValidateAndNormalize(reqAuto, null);

        key1.Should().Be("idem-1");
        hashAB.Should().Be(hashBA, "canonical request_hash must not depend on item order");
        hashAB.Should().NotBe(hashAuto, "changing auto_fulfill must change canonical request_hash");

        var dupAct = () => OrderRequestHasher.ValidateAndNormalize(
            new CreateOrderRequest(new[] { new CreateOrderItemRequest(prodA, 1), new CreateOrderItemRequest(prodA, 2) }),
            null);
        dupAct.Should().Throw<DomainException>().Which.ErrorCode.Should().Be("DUPLICATE_ORDER_ITEMS");
    }

    private sealed class FakeHostEnvironment : IHostEnvironment
    {
        public FakeHostEnvironment(string environmentName)
        {
            EnvironmentName = environmentName;
        }

        public string EnvironmentName { get; set; }
        public string ApplicationName { get; set; } = "OrderPulse.Api";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
