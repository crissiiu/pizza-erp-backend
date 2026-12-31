namespace PizzaERP.Customer.Domain;

public static class LoyaltyPolicy
{
    // Values are configured by the tenant. No implicit exchange rate or historical rule upgrade.
    public static long Earn(decimal orderAmount, decimal refunded, long vndPerPoint, long cap)
    {
        if (orderAmount < 0 || refunded < 0 || refunded > orderAmount || vndPerPoint < 1 || cap < 1)
            throw new ArgumentException("Invalid loyalty calculation.");
        return checked((long)Math.Min(cap, decimal.Floor((orderAmount - refunded) / vndPerPoint)));
    }
}
