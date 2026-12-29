using FluentValidation;

namespace OrderPulse.QaFramework.Contracts;

public sealed record QaRegisterRequest(string Email, string Password);

public sealed record QaLoginRequest(string Email, string Password);

public sealed record QaRefreshTokenRequest(string RefreshToken);

public sealed record QaLogoutRequest(string? RefreshToken);

public sealed record QaUserProfile(
    Guid Id,
    string Email,
    string Role,
    bool IsActive,
    DateTimeOffset CreatedAt);

public sealed record QaAuthTokens(
    string AccessToken,
    string RefreshToken,
    string TokenType,
    int ExpiresIn,
    QaUserProfile User);

public sealed record QaProduct(
    Guid Id,
    string Sku,
    string Name,
    decimal Price,
    string Currency,
    int StockTotal,
    int StockAvailable,
    int StockReserved,
    bool IsActive,
    DateTimeOffset UpdatedAt);

public sealed record QaCreateProductRequest(
    string Sku,
    string Name,
    decimal Price,
    string Currency,
    int InitialStock);

public sealed record QaAdjustStockRequest(
    int Delta,
    string? Reason = null);

public sealed record QaCreateOrderItemRequest(
    Guid ProductId,
    int Quantity);

public sealed record QaCreateOrderRequest(
    IReadOnlyList<QaCreateOrderItemRequest> Items,
    bool AutoFulfill = false);

public sealed record QaOrderItem(
    Guid Id,
    Guid ProductId,
    string Sku,
    string Name,
    int Quantity,
    decimal UnitPrice,
    decimal LineTotal);

public sealed record QaOrder(
    Guid Id,
    Guid UserId,
    string Status,
    string Currency,
    decimal TotalAmount,
    bool AutoFulfill,
    string? IdempotencyKey,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<QaOrderItem> Items);

public sealed record QaHealthStatus(
    string Status,
    string Postgres,
    string RabbitMq,
    DateTimeOffset Timestamp);

public sealed record QaProblemDetails(
    string? Type,
    string? Title,
    int? Status,
    string? Detail,
    string? Instance,
    string? ErrorCode,
    string? TraceId);

// Realtime event contracts (independent of src/*)
public sealed record QaOrderItemEvent(
    Guid ProductId,
    string Sku,
    string Name,
    int Quantity,
    decimal UnitPrice);

public sealed record QaOrderCreatedEvent(
    Guid OrderId,
    Guid UserId,
    string Status,
    string Currency,
    decimal TotalAmount,
    bool AutoFulfill,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<QaOrderItemEvent> Items);

public sealed record QaOrderStatusChangedEvent(
    Guid OrderId,
    Guid UserId,
    string PreviousStatus,
    string NewStatus,
    DateTimeOffset UpdatedAt);

public sealed record QaStockUpdatedEvent(
    Guid ProductId,
    string Sku,
    int StockTotal,
    int StockAvailable,
    int StockReserved,
    DateTimeOffset UpdatedAt);

// Independent FluentValidation validators
public sealed class QaUserProfileValidator : AbstractValidator<QaUserProfile>
{
    private static readonly string[] AllowedRoles = { "Customer", "Operator", "Admin" };

    public QaUserProfileValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x.Email).NotEmpty().EmailAddress();
        RuleFor(x => x.Role).Must(r => AllowedRoles.Contains(r, StringComparer.Ordinal));
        RuleFor(x => x.CreatedAt).NotEqual(default(DateTimeOffset));
    }
}

public sealed class QaAuthTokensValidator : AbstractValidator<QaAuthTokens>
{
    public QaAuthTokensValidator()
    {
        RuleFor(x => x.AccessToken).NotEmpty().Must(t => t.StartsWith("eyJ", StringComparison.Ordinal));
        RuleFor(x => x.RefreshToken).NotEmpty().MinimumLength(20);
        RuleFor(x => x.TokenType).Equal("Bearer");
        RuleFor(x => x.ExpiresIn).GreaterThan(0);
        RuleFor(x => x.User).NotNull().SetValidator(new QaUserProfileValidator());
    }
}

public sealed class QaProductValidator : AbstractValidator<QaProduct>
{
    private static readonly string[] AllowedCurrencies = { "RUB", "USD", "EUR" };

    public QaProductValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x.Sku).NotEmpty().MaximumLength(64);
        RuleFor(x => x.Name).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Price).GreaterThan(0m);
        RuleFor(x => x.Currency).Must(c => AllowedCurrencies.Contains(c, StringComparer.Ordinal));
        RuleFor(x => x.StockTotal).GreaterThanOrEqualTo(0);
        RuleFor(x => x.StockAvailable).GreaterThanOrEqualTo(0);
        RuleFor(x => x.StockReserved).GreaterThanOrEqualTo(0);
        RuleFor(x => x)
            .Must(p => p.StockAvailable + p.StockReserved == p.StockTotal)
            .WithMessage("Inventory conservation violated: stock_available + stock_reserved != stock_total.");
    }
}

public sealed class QaOrderValidator : AbstractValidator<QaOrder>
{
    private static readonly string[] AllowedStatuses = { "Reserved", "Packed", "Shipped", "Cancelled" };
    private static readonly string[] AllowedCurrencies = { "RUB", "USD", "EUR" };

    public QaOrderValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.Status).Must(s => AllowedStatuses.Contains(s, StringComparer.Ordinal));
        RuleFor(x => x.Currency).Must(c => AllowedCurrencies.Contains(c, StringComparer.Ordinal));
        RuleFor(x => x.TotalAmount).GreaterThan(0m);
        RuleFor(x => x.Items).NotEmpty();
        RuleForEach(x => x.Items).ChildRules(item =>
        {
            item.RuleFor(i => i.Id).NotEmpty();
            item.RuleFor(i => i.ProductId).NotEmpty();
            item.RuleFor(i => i.Quantity).GreaterThan(0);
            item.RuleFor(i => i.UnitPrice).GreaterThan(0m);
            item.RuleFor(i => i).Must(i => i.LineTotal == i.Quantity * i.UnitPrice)
                .WithMessage("Order item line_total must equal quantity * unit_price.");
        });
        RuleFor(x => x)
            .Must(o => o.Items is not null && o.TotalAmount == o.Items.Sum(i => i.Quantity * i.UnitPrice))
            .WithMessage("Order total_amount must equal SUM(quantity * unit_price).");
    }
}

public sealed class QaHealthStatusValidator : AbstractValidator<QaHealthStatus>
{
    public QaHealthStatusValidator()
    {
        RuleFor(x => x.Status).NotEmpty();
        RuleFor(x => x.Postgres).NotEmpty();
        RuleFor(x => x.RabbitMq).NotEmpty();
    }
}

public sealed class QaProblemDetailsValidator : AbstractValidator<QaProblemDetails>
{
    public QaProblemDetailsValidator()
    {
        RuleFor(x => x.Title).NotEmpty();
        RuleFor(x => x.Status).NotNull().InclusiveBetween(400, 599);
        RuleFor(x => x.ErrorCode).NotEmpty();
        RuleFor(x => x.TraceId).NotEmpty();
    }
}
