using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace OrderPulse.QaFramework.Ui.Pages;

public abstract class BasePage
{
    protected BasePage(IPage page)
    {
        Page = page ?? throw new ArgumentNullException(nameof(page));
    }

    public IPage Page { get; }

    protected ILocator ByTestId(string testId) => Page.GetByTestId(testId);
}

public sealed class LoginPage : BasePage
{
    public LoginPage(IPage page)
        : base(page)
    {
    }

    public ILocator EmailInput => ByTestId("email-input");
    public ILocator PasswordInput => ByTestId("password-input");
    public ILocator SubmitButton => ByTestId("login-submit");
    public ILocator RegisterTab => ByTestId("register-tab");
    public ILocator LoginTab => ByTestId("login-tab");
    public ILocator AuthError => ByTestId("auth-error");
    public ILocator CurrentUserBadge => ByTestId("current-user-badge");
    public ILocator RealtimeStatus => ByTestId("realtime-status");

    public async Task NavigateAsync()
    {
        await Page.GotoAsync("/");
        await Expect(EmailInput).ToBeVisibleAsync();
    }

    public async Task RegisterAndSignInAsync(string email, string password)
    {
        await RegisterTab.ClickAsync();
        await EmailInput.FillAsync(email);
        await PasswordInput.FillAsync(password);
        await SubmitButton.ClickAsync();
        await Expect(CurrentUserBadge).ToContainTextAsync(email);
        await Expect(RealtimeStatus).ToHaveTextAsync("Live", new LocatorAssertionsToHaveTextOptions { Timeout = 10_000 });
    }

    public async Task SignInAsync(string email, string password)
    {
        await LoginTab.ClickAsync();
        await EmailInput.FillAsync(email);
        await PasswordInput.FillAsync(password);
        await SubmitButton.ClickAsync();
        await Expect(CurrentUserBadge).ToContainTextAsync(email);
        await Expect(RealtimeStatus).ToHaveTextAsync("Live", new LocatorAssertionsToHaveTextOptions { Timeout = 10_000 });
    }

    public async Task AttemptInvalidSignInAsync(string email, string wrongPassword)
    {
        await LoginTab.ClickAsync();
        await EmailInput.FillAsync(email);
        await PasswordInput.FillAsync(wrongPassword);
        await SubmitButton.ClickAsync();
        await Expect(AuthError).ToBeVisibleAsync();
    }
}

public sealed class CatalogPage : BasePage
{
    public CatalogPage(IPage page)
        : base(page)
    {
    }

    public ILocator AutoFulfillToggle => ByTestId("auto-fulfill-toggle");
    public ILocator CheckoutSubmit => ByTestId("checkout-submit");

    public ILocator ProductCard(string sku) => ByTestId($"product-card-{sku}");
    public ILocator ProductAvailable(string sku) => ByTestId($"product-available-{sku}");
    public ILocator AddToCartButton(string sku) => ByTestId($"add-to-cart-{sku}");

    public async Task ExpectAvailableStockAsync(string sku, int expectedAvailable, int timeoutMs = 10_000)
    {
        await Expect(ProductAvailable(sku)).ToHaveTextAsync(
            expectedAvailable.ToString(),
            new LocatorAssertionsToHaveTextOptions { Timeout = timeoutMs });
    }

    public async Task AddToCartAsync(string sku, int quantity = 1)
    {
        await Expect(ProductCard(sku)).ToBeVisibleAsync();
        for (var i = 0; i < quantity; i++)
        {
            await AddToCartButton(sku).ClickAsync();
        }
    }

    public async Task SetAutoFulfillAsync(bool enabled)
    {
        if (enabled)
        {
            await AutoFulfillToggle.CheckAsync();
        }
        else
        {
            await AutoFulfillToggle.UncheckAsync();
        }
    }

    public async Task PlaceOrderAsync()
    {
        await Expect(CheckoutSubmit).ToBeEnabledAsync();
        await CheckoutSubmit.ClickAsync();
    }
}

public sealed class OrdersPage : BasePage
{
    public OrdersPage(IPage page)
        : base(page)
    {
    }

    public ILocator OrderRow(Guid orderId) => ByTestId($"order-row-{orderId:D}");
    public ILocator OrderStatus(Guid orderId) => ByTestId($"order-status-{orderId:D}");
    public ILocator CancelButton(Guid orderId) => ByTestId($"cancel-order-{orderId:D}");
    public ILocator AdvanceButton(Guid orderId) => ByTestId($"advance-order-{orderId:D}");

    public async Task<Guid> WaitForLatestOrderIdAsync()
    {
        var firstRow = Page.Locator("[data-testid^='order-row-']").First;
        await Expect(firstRow).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 10_000 });
        var attr = await firstRow.GetAttributeAsync("data-testid")
            ?? throw new InvalidOperationException("Order row missing data-testid attribute.");
        var rawGuid = attr["order-row-".Length..];
        return Guid.Parse(rawGuid);
    }

    public async Task ExpectOrderStatusAsync(Guid orderId, string expectedStatus, int timeoutMs = 15_000)
    {
        await Expect(OrderStatus(orderId)).ToHaveTextAsync(
            expectedStatus,
            new LocatorAssertionsToHaveTextOptions { Timeout = timeoutMs });
    }

    public async Task CancelOrderAsync(Guid orderId)
    {
        await CancelButton(orderId).ClickAsync();
        await ExpectOrderStatusAsync(orderId, "Cancelled");
    }
}

public sealed class AdminInventoryPage : BasePage
{
    public AdminInventoryPage(IPage page)
        : base(page)
    {
    }

    public ILocator AdminPanel => ByTestId("admin-panel");
    public ILocator StockDeltaInput(string sku) => ByTestId($"stock-delta-{sku}");
    public ILocator StockApplyButton(string sku) => ByTestId($"stock-apply-{sku}");

    public async Task ExpectPanelHiddenAsync()
    {
        await Expect(AdminPanel).ToBeHiddenAsync();
    }

    public async Task ExpectPanelVisibleAsync()
    {
        await Expect(AdminPanel).ToBeVisibleAsync();
    }

    public async Task ApplyStockDeltaAsync(string sku, int delta)
    {
        await ExpectPanelVisibleAsync();
        await StockDeltaInput(sku).FillAsync(delta.ToString());
        await StockApplyButton(sku).ClickAsync();
    }
}
