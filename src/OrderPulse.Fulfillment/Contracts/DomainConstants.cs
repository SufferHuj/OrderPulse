namespace OrderPulse.Fulfillment.Contracts;

public static class UserRoles
{
    public const string Customer = "Customer";
    public const string Operator = "Operator";
    public const string Admin = "Admin";

    public static readonly string[] All = { Customer, Operator, Admin };
}

public static class OrderStatuses
{
    public const string Reserved = "Reserved";
    public const string Packed = "Packed";
    public const string Shipped = "Shipped";
    public const string Cancelled = "Cancelled";
}

public static class ReservationStatuses
{
    public const string Active = "Active";
    public const string Committed = "Committed";
    public const string Released = "Released";
}

public static class SupportedCurrencies
{
    public static readonly HashSet<string> All = new(StringComparer.Ordinal)
    {
        "RUB",
        "USD",
        "EUR"
    };
}

public static class OutboxEventTypes
{
    public const string OrderCreated = "OrderCreated";
    public const string OrderStatusChanged = "OrderStatusChanged";
}
