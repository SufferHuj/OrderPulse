using FluentAssertions;
using OrderPulse.QaFramework.Ui;
using OrderPulse.QaFramework.Ui.Pages;
using OrderPulse.TestHarness;
using Xunit;

namespace OrderPulse.Tests.E2E;

[Collection(OrderPulseEnvironmentFixture.CollectionName)]
public sealed class StorefrontPlaywrightUiE2ETests
{
    private readonly OrderPulseEnvironmentFixture _env;

    public StorefrontPlaywrightUiE2ETests(OrderPulseEnvironmentFixture env)
    {
        _env = env;
    }

    [Fact]
    public async Task CustomerCheckoutWithAutoFulfill_UpdatesStatusLiveToShippedWithoutReload_AndMatchesPostgres()
    {
        var gen = _env.CreateDataGenerator(nameof(CustomerCheckoutWithAutoFulfill_UpdatesStatusLiveToShippedWithoutReload_AndMatchesPostgres));
        var adminClient = _env.CreateApiClient().WithToken((await _env.LoginAsAdminAsync()).AccessToken);

        var prod1 = await adminClient.CreateProductAsync(gen.NextProduct("RUB", initialStock: 10, fixedPrice: 1200.00m));
        var prod2 = await adminClient.CreateProductAsync(gen.NextProduct("RUB", initialStock: 8, fixedPrice: 800.00m));
        var creds = gen.NextUserCredentials("ui-auto");

        await PlaywrightSession.RunAsync(
            _env.BaseUrl,
            _env.Settings,
            _env.Masker,
            nameof(CustomerCheckoutWithAutoFulfill_UpdatesStatusLiveToShippedWithoutReload_AndMatchesPostgres),
            async session =>
            {
                var loginPage = new LoginPage(session.Page);
                var catalogPage = new CatalogPage(session.Page);
                var ordersPage = new OrdersPage(session.Page);

                await loginPage.NavigateAsync();
                await loginPage.RegisterAndSignInAsync(creds.Email, creds.Password);

                await catalogPage.AddToCartAsync(prod1.Sku, quantity: 1);
                await catalogPage.AddToCartAsync(prod2.Sku, quantity: 2);
                await catalogPage.SetAutoFulfillAsync(enabled: true);
                await catalogPage.PlaceOrderAsync();

                var orderId = await ordersPage.WaitForLatestOrderIdAsync();

                // Verify live SignalR update without page reload.
                await ordersPage.ExpectOrderStatusAsync(orderId, "Shipped", timeoutMs: 15_000);

                var dbOrder = await _env.DbVerifier.AssertOrderTotalMatchesItemsAsync(orderId);
                dbOrder.Status.Should().Be("Shipped");
                dbOrder.TotalAmount.Should().Be(1200.00m + 2 * 800.00m);

                var dbStock1 = await _env.DbVerifier.AssertProductConservationAsync(prod1.Id);
                dbStock1.StockTotal.Should().Be(9);
                dbStock1.StockAvailable.Should().Be(9);
            });
    }

    [Fact]
    public async Task CustomerManualOrderAndCancel_RestoresAvailableStockInCatalog_AndReleasesReservationInPostgres()
    {
        var gen = _env.CreateDataGenerator(nameof(CustomerManualOrderAndCancel_RestoresAvailableStockInCatalog_AndReleasesReservationInPostgres));
        var adminClient = _env.CreateApiClient().WithToken((await _env.LoginAsAdminAsync()).AccessToken);

        var product = await adminClient.CreateProductAsync(gen.NextProduct("USD", initialStock: 6, fixedPrice: 45.00m));
        var creds = gen.NextUserCredentials("ui-cancel");

        await PlaywrightSession.RunAsync(
            _env.BaseUrl,
            _env.Settings,
            _env.Masker,
            nameof(CustomerManualOrderAndCancel_RestoresAvailableStockInCatalog_AndReleasesReservationInPostgres),
            async session =>
            {
                var loginPage = new LoginPage(session.Page);
                var catalogPage = new CatalogPage(session.Page);
                var ordersPage = new OrdersPage(session.Page);

                await loginPage.NavigateAsync();
                await loginPage.RegisterAndSignInAsync(creds.Email, creds.Password);

                await catalogPage.ExpectAvailableStockAsync(product.Sku, 6);
                await catalogPage.AddToCartAsync(product.Sku, quantity: 2);
                await catalogPage.SetAutoFulfillAsync(enabled: false);
                await catalogPage.PlaceOrderAsync();

                var orderId = await ordersPage.WaitForLatestOrderIdAsync();
                await ordersPage.ExpectOrderStatusAsync(orderId, "Reserved");
                await catalogPage.ExpectAvailableStockAsync(product.Sku, 4);

                await ordersPage.CancelOrderAsync(orderId);
                await catalogPage.ExpectAvailableStockAsync(product.Sku, 6);

                var dbOrder = await _env.DbVerifier.GetOrderSnapshotAsync(orderId);
                dbOrder.Status.Should().Be("Cancelled");
                dbOrder.ReservationStatuses.Should().AllBe("Released");

                var dbStock = await _env.DbVerifier.AssertProductConservationAsync(product.Id);
                dbStock.StockAvailable.Should().Be(6);
                dbStock.StockReserved.Should().Be(0);
            });
    }

    [Fact]
    public async Task UiRbac_CustomerCannotSeeAdminPanel_WhileAdminReplenishesStockWithLiveCatalogUpdate()
    {
        var gen = _env.CreateDataGenerator(nameof(UiRbac_CustomerCannotSeeAdminPanel_WhileAdminReplenishesStockWithLiveCatalogUpdate));
        var adminClient = _env.CreateApiClient().WithToken((await _env.LoginAsAdminAsync()).AccessToken);
        var product = await adminClient.CreateProductAsync(gen.NextProduct("EUR", initialStock: 5, fixedPrice: 90.00m));
        var customerCreds = gen.NextUserCredentials("ui-rbac");

        // 1. Customer session: admin panel must stay hidden
        await PlaywrightSession.RunAsync(
            _env.BaseUrl,
            _env.Settings,
            _env.Masker,
            "UiRbac_CustomerSession",
            async customerSession =>
            {
                var loginPage = new LoginPage(customerSession.Page);
                var adminPage = new AdminInventoryPage(customerSession.Page);

                await loginPage.NavigateAsync();
                await loginPage.RegisterAndSignInAsync(customerCreds.Email, customerCreds.Password);
                await adminPage.ExpectPanelHiddenAsync();
            });

        // 2. Admin session: admin panel visible, stock replenishment updates catalog and PostgreSQL
        await PlaywrightSession.RunAsync(
            _env.BaseUrl,
            _env.Settings,
            _env.Masker,
            "UiRbac_AdminSession",
            async adminSession =>
            {
                var loginPage = new LoginPage(adminSession.Page);
                var catalogPage = new CatalogPage(adminSession.Page);
                var adminPage = new AdminInventoryPage(adminSession.Page);

                await loginPage.NavigateAsync();
                await loginPage.SignInAsync(_env.Settings.BootstrapAdminEmail, _env.Settings.BootstrapAdminPassword);
                await adminPage.ExpectPanelVisibleAsync();

                await catalogPage.ExpectAvailableStockAsync(product.Sku, 5);
                await adminPage.ApplyStockDeltaAsync(product.Sku, delta: 7);
                await catalogPage.ExpectAvailableStockAsync(product.Sku, 12);

                var dbStock = await _env.DbVerifier.AssertProductConservationAsync(product.Id);
                dbStock.StockTotal.Should().Be(12);
                dbStock.StockAvailable.Should().Be(12);
            });
    }

    [Fact]
    public async Task NegativeLogin_DisplaysErrorBanner_AndLeaksZeroSecretsInConsole()
    {
        var gen = _env.CreateDataGenerator(nameof(NegativeLogin_DisplaysErrorBanner_AndLeaksZeroSecretsInConsole));
        var (user, _, _) = await _env.RegisterAndLoginCustomerAsync("ui-neg-login");
        const string attemptedWrongPassword = "WrongAttemptSecret#2026!";
        _env.Masker.RegisterSecret(attemptedWrongPassword);

        await PlaywrightSession.RunAsync(
            _env.BaseUrl,
            _env.Settings,
            _env.Masker,
            nameof(NegativeLogin_DisplaysErrorBanner_AndLeaksZeroSecretsInConsole),
            async session =>
            {
                var loginPage = new LoginPage(session.Page);
                await loginPage.NavigateAsync();
                await loginPage.AttemptInvalidSignInAsync(user.Email, attemptedWrongPassword);

                var errorText = await loginPage.AuthError.InnerTextAsync();
                errorText.Should().NotBeNullOrWhiteSpace();
                errorText.Should().NotContain(attemptedWrongPassword);

                foreach (var consoleMsg in session.MaskedConsoleMessages)
                {
                    consoleMsg.Should().NotContain(attemptedWrongPassword);
                    consoleMsg.Should().NotContain("eyJ");
                }
            });
    }
}
