using FluentAssertions;
using OrderPulse.QaFramework.Config;
using OrderPulse.QaFramework.Contracts;
using OrderPulse.QaFramework.Data;
using OrderPulse.QaFramework.Polling;
using OrderPulse.QaFramework.Reporting;
using Xunit;

namespace OrderPulse.Tests.Unit;

public sealed class ValidatorsAndDataGeneratorTests
{
    [Fact]
    public void SeededDataGenerator_IsDeterministicForSameScope_AndIsolatedAcrossScopes()
    {
        var genA1 = new SeededDataGenerator(20261226, "OrderCreationTest");
        var genA2 = new SeededDataGenerator(20261226, "OrderCreationTest");
        var genB = new SeededDataGenerator(20261226, "CancelRaceTest");

        var userA1 = genA1.NextUserCredentials();
        var userA2 = genA2.NextUserCredentials();
        var userB = genB.NextUserCredentials();

        userA1.Should().Be(userA2);
        userA1.Email.Should().NotBe(userB.Email);

        var prodA1 = genA1.NextProduct("USD", 15);
        var prodA2 = genA2.NextProduct("USD", 15);
        prodA1.Should().Be(prodA2);
        prodA1.Price.Should().BeGreaterThan(0m);

        genA1.NextIdempotencyKey().Should().Be(genA2.NextIdempotencyKey());
    }

    [Fact]
    public void TestSettings_ReadsEnvironmentOverridesCleanly()
    {
        var env = new Dictionary<string, string?>
        {
            ["TEST_BASE_URL"] = "http://127.0.0.1:5000",
            ["TEST_GRPC_URL"] = "http://127.0.0.1:5001",
            ["TEST_SEED"] = "998877",
            ["PW_HEADED"] = "1",
            ["TEST_RABBITMQ_PORT"] = "5673"
        };

        var settings = TestSettings.FromEnvironment(k => env.GetValueOrDefault(k));

        settings.IsExternalSutMode.Should().BeTrue();
        settings.ExternalBaseUrl.Should().Be("http://127.0.0.1:5000");
        settings.ExternalGrpcUrl.Should().Be("http://127.0.0.1:5001");
        settings.GlobalSeed.Should().Be(998877);
        settings.PlaywrightHeaded.Should().BeTrue();
        settings.RabbitMqPort.Should().Be(5673);
    }

    [Fact]
    public void ContractValidators_EnforceDomainAndRfc7807Rules()
    {
        var userValidator = new QaUserProfileValidator();
        userValidator.Validate(new QaUserProfile(Guid.NewGuid(), "u@test.local", "Customer", true, DateTimeOffset.UtcNow))
            .IsValid.Should().BeTrue();
        userValidator.Validate(new QaUserProfile(Guid.Empty, "bad", "SuperRoot", true, default))
            .IsValid.Should().BeFalse();

        var authValidator = new QaAuthTokensValidator();
        authValidator.Validate(new QaAuthTokens(
            "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.sig",
            "refresh_token_at_least_twenty_chars",
            "Bearer",
            1800,
            new QaUserProfile(Guid.NewGuid(), "u@test.local", "Admin", true, DateTimeOffset.UtcNow)))
            .IsValid.Should().BeTrue();

        var orderValidator = new QaOrderValidator();
        var itemId = Guid.NewGuid();
        var prodId = Guid.NewGuid();
        var validOrder = new QaOrder(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "Reserved",
            "EUR",
            300.00m,
            false,
            "idem-1",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            new[] { new QaOrderItem(itemId, prodId, "SKU-1", "Item", 3, 100.00m, 300.00m) });
        orderValidator.Validate(validOrder).IsValid.Should().BeTrue();

        var mismatchedTotalOrder = validOrder with { TotalAmount = 999.00m };
        orderValidator.Validate(mismatchedTotalOrder).IsValid.Should().BeFalse();

        var problemValidator = new QaProblemDetailsValidator();
        problemValidator.Validate(new QaProblemDetails("about:blank", "Conflict", 409, "Out of stock", "/orders", "INSUFFICIENT_STOCK", "trace-1"))
            .IsValid.Should().BeTrue();
        problemValidator.Validate(new QaProblemDetails(null, "", 200, null, null, "", ""))
            .IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task AllureSafe_ExecutesCleanlyInsideAndOutsideSteps()
    {
        var value = await AllureSafe.StepAsync("Unit test step", () => Task.FromResult(42));
        value.Should().Be(42);
        await AllureSafe.StepAsync("Void step", () => Task.CompletedTask);
        AllureSafe.AddTextAttachment("sample", "text/plain", "safe content");
    }

    [Fact]
    public async Task BoundedPoller_ReturnsOnMatch_AndThrowsInformativeTimeoutWhenExpired()
    {
        var attempts = 0;
        var matched = await BoundedPoller.WaitForAsync(
            _ =>
            {
                attempts++;
                return Task.FromResult((attempts >= 2, attempts >= 2 ? "ready" : null));
            },
            TimeSpan.FromSeconds(1),
            TimeSpan.FromMilliseconds(10),
            () => "should not time out");

        matched.Should().Be("ready");
        attempts.Should().Be(2);

        var timeoutAct = async () => await BoundedPoller.WaitUntilAsync(
            _ => Task.FromResult(false),
            TimeSpan.FromMilliseconds(40),
            TimeSpan.FromMilliseconds(10),
            () => "custom timeout diagnostic");

        await timeoutAct.Should().ThrowAsync<TimeoutException>().WithMessage("custom timeout diagnostic");
    }

    [Fact]
    public void DatabaseSettings_UseComposePortUnlessOverridden()
    {
        var env = new Dictionary<string, string>();
        TestSettings Load() => TestSettings.FromEnvironment(k => env.GetValueOrDefault(k));

        Load().DatabaseConnectionString.Should().Contain("Port=5438;");
        env["POSTGRES_PORT"] = "5439";
        Load().DatabaseConnectionString.Should().Contain("Port=5439;");
        env["TEST_DB_CONNECTION"] = "Host=db;Port=5450;";
        Load().DatabaseConnectionString.Should().Be(env["TEST_DB_CONNECTION"]);
    }

    [Theory]
    [InlineData("TEST_BASE_URL")]
    [InlineData("TEST_GRPC_URL")]
    public void InvalidEndpointsDoNotExposeCredentials(string name)
    {
        // xUnit includes theory arguments in public test reports.
        var value = name == "TEST_BASE_URL" ? "https://user:private-value@host" : "http://host?token=private-value";
        var load = () => TestSettings.FromEnvironment(key => key == name ? value : null);
        var error = load.Should().Throw<ArgumentException>().Which;
        error.Message.Should().Contain(name).And.NotContain("private-value");
    }

    [Theory]
    [InlineData("POSTGRES_PORT", "-1")]
    [InlineData("TEST_RABBITMQ_PORT", "65536")]
    [InlineData("TEST_RABBITMQ_PORT", "not-a-port")]
    public void InvalidPortsFailBeforeStartingTheEnvironment(string name, string value)
    {
        var load = () => TestSettings.FromEnvironment(key => key == name ? value : null);
        load.Should().Throw<ArgumentException>().Which.Message.Should().NotContain(value);
    }

    [Fact]
    public async Task PollingDeadline_CancelsAnActiveProbe()
    {
        var wait = () => BoundedPoller.WaitUntilAsync(
            async token =>
            {
                await Task.Delay(TimeSpan.FromSeconds(1), token);
                return true;
            },
            TimeSpan.FromMilliseconds(50),
            TimeSpan.FromMilliseconds(10),
            () => "probe timed out");

        await wait.Should().ThrowAsync<TimeoutException>().WithMessage("probe timed out");
    }

    [Fact]
    public async Task Polling_RespectsCallerCancellationBeforeFirstProbe()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var wait = () => BoundedPoller.WaitUntilAsync(
            _ => Task.FromResult(true),
            TimeSpan.FromSeconds(1),
            TimeSpan.FromMilliseconds(10),
            () => "unexpected timeout",
            source.Token);

        await wait.Should().ThrowAsync<OperationCanceledException>();
    }
}
