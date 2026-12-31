using System.Net;
using FluentAssertions;
using OrderPulse.QaFramework.Contracts;
using OrderPulse.TestHarness;
using Xunit;

namespace OrderPulse.Tests.Api;

[Collection(OrderPulseEnvironmentFixture.CollectionName)]
public sealed class AuthAndRbacApiTests
{
    private readonly OrderPulseEnvironmentFixture _env;

    public AuthAndRbacApiTests(OrderPulseEnvironmentFixture env)
    {
        _env = env;
    }

    [Fact]
    public async Task HealthEndpoint_ReportsHealthyPostgresAndRabbitMq()
    {
        var health = await _env.CreateApiClient().GetHealthAsync();

        health.Status.Should().Be("healthy");
        health.Postgres.Should().Be("healthy");
        health.RabbitMq.Should().Be("healthy");
    }

    [Fact]
    public async Task AuthLifecycle_Register_Duplicate409_Login_Me_RefreshRotation_ReuseDetection_AndLogout()
    {
        var gen = _env.CreateDataGenerator(nameof(AuthLifecycle_Register_Duplicate409_Login_Me_RefreshRotation_ReuseDetection_AndLogout));
        var anon = _env.CreateApiClient();
        var creds = gen.NextUserCredentials("auth");

        // 1. Register succeeds with Customer role
        var profile = await anon.RegisterAsync(creds);
        profile.Email.Should().Be(creds.Email);
        profile.Role.Should().Be("Customer");

        // 2. Duplicate registration returns 409 ProblemDetails with error_code
        var (dupProblem, _) = await anon.ExpectProblemAsync(
            HttpMethod.Post,
            "/api/v1/auth/register",
            creds,
            HttpStatusCode.Conflict);
        dupProblem.ErrorCode.Should().Be("EMAIL_ALREADY_EXISTS");

        // 3. Login + /me
        var initialTokens = await anon.LoginAsync(new QaLoginRequest(creds.Email, creds.Password));
        var authed = anon.WithToken(initialTokens.AccessToken);
        var me = await authed.GetMeAsync();
        me.Id.Should().Be(profile.Id);

        // 4. Refresh rotates token pair
        var rotatedTokens = await anon.RefreshAsync(initialTokens.RefreshToken);
        rotatedTokens.RefreshToken.Should().NotBe(initialTokens.RefreshToken);

        // 5. Refresh token reuse detection: replaying an old refresh token revokes the entire token family.
        var (reuseProblem, _) = await anon.ExpectProblemAsync(
            HttpMethod.Post,
            "/api/v1/auth/refresh",
            new QaRefreshTokenRequest(initialTokens.RefreshToken),
            HttpStatusCode.Unauthorized);
        reuseProblem.ErrorCode.Should().Be("REFRESH_TOKEN_REUSED");

        // Newly rotated token in the same family must also be rejected.
        var (revokedFamilyProblem, _) = await anon.ExpectProblemAsync(
            HttpMethod.Post,
            "/api/v1/auth/refresh",
            new QaRefreshTokenRequest(rotatedTokens.RefreshToken),
            HttpStatusCode.Unauthorized);
        revokedFamilyProblem.ErrorCode.Should().Be("REFRESH_TOKEN_REUSED");

        // 6. Fresh login -> logout -> refresh rejected
        var secondSession = await anon.LoginAsync(new QaLoginRequest(creds.Email, creds.Password));
        await anon.WithToken(secondSession.AccessToken).LogoutAsync(secondSession.RefreshToken);

        await anon.ExpectProblemAsync(
            HttpMethod.Post,
            "/api/v1/auth/refresh",
            new QaRefreshTokenRequest(secondSession.RefreshToken),
            HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task RbacMatrix_EnforcesCustomerOperatorAdminBoundaries_OrderOwnership_AndInternalSecret()
    {
        var gen = _env.CreateDataGenerator(nameof(RbacMatrix_EnforcesCustomerOperatorAdminBoundaries_OrderOwnership_AndInternalSecret));
        var adminTokens = await _env.LoginAsAdminAsync();
        var operatorTokens = await _env.LoginAsOperatorAsync();
        var adminClient = _env.CreateApiClient().WithToken(adminTokens.AccessToken);
        var operatorClient = _env.CreateApiClient().WithToken(operatorTokens.AccessToken);

        var (_, _, customerAClient) = await _env.RegisterAndLoginCustomerAsync("rbac-cust-a");
        var (_, _, customerBClient) = await _env.RegisterAndLoginCustomerAsync("rbac-cust-b");

        // Customer & Operator cannot create products (403); Admin can (201)
        var newProdReq = gen.NextProduct("RUB", initialStock: 10);
        await customerAClient.ExpectProblemAsync(HttpMethod.Post, "/api/v1/admin/products", newProdReq, HttpStatusCode.Forbidden);
        await operatorClient.ExpectProblemAsync(HttpMethod.Post, "/api/v1/admin/products", newProdReq, HttpStatusCode.Forbidden);
        var product = await adminClient.CreateProductAsync(newProdReq);

        // Customer cannot adjust stock (403); Operator can (200)
        await customerAClient.ExpectProblemAsync(
            HttpMethod.Patch,
            $"/api/v1/admin/products/{product.Id:D}/stock",
            new QaAdjustStockRequest(5),
            HttpStatusCode.Forbidden);
        var adjusted = await operatorClient.AdjustStockAsync(product.Id, 5);
        adjusted.StockAvailable.Should().Be(15);

        // Customer A creates order; Customer B gets 403 trying to view or cancel it
        var (orderA, _) = await customerAClient.CreateOrderAsync(
            new QaCreateOrderRequest(new[] { new QaCreateOrderItemRequest(product.Id, 2) }, AutoFulfill: false));

        await customerBClient.ExpectProblemAsync(HttpMethod.Get, $"/api/v1/orders/{orderA.Id:D}", null, HttpStatusCode.Forbidden);
        await customerBClient.ExpectProblemAsync(HttpMethod.Post, $"/api/v1/orders/{orderA.Id:D}/cancel", null, HttpStatusCode.Forbidden);

        // Customer A cannot manually advance order (403); Operator can view and advance it (200)
        await customerAClient.ExpectProblemAsync(HttpMethod.Post, $"/api/v1/orders/{orderA.Id:D}/advance", null, HttpStatusCode.Forbidden);
        var operatorSeen = await operatorClient.GetOrderAsync(orderA.Id);
        operatorSeen.Id.Should().Be(orderA.Id);

        // Internal realtime notify endpoint rejects missing/wrong X-Internal-Secret with 401
        var (internalProblem, _) = await _env.CreateApiClient().ExpectProblemAsync(
            HttpMethod.Post,
            "/api/v1/internal/realtime/notify",
            new { notification_type = "ping" },
            HttpStatusCode.Unauthorized,
            new Dictionary<string, string> { ["X-Internal-Secret"] = "wrong-secret" });
        internalProblem.ErrorCode.Should().Be("INVALID_INTERNAL_SECRET");
    }
}
