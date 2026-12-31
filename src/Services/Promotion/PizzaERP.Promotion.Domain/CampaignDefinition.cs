namespace PizzaERP.Promotion.Domain;

// Campaign windows are explicit instants. Published versions are never rewritten.
public sealed record CampaignDefinition(string Code, Guid[] StoreIds, DateTimeOffset StartsAt,
    DateTimeOffset EndsAt, int GlobalLimit, int PerCustomerLimit, decimal MinimumSpend,
    decimal FixedDiscount, int BasisPoints, decimal MaximumDiscount, int ReservationSeconds, bool Enabled)
{
    public string NormalizedCode => Code?.Trim().ToUpperInvariant() ?? "";
    public void Validate()
    {
        var code = NormalizedCode;
        if (code.Length is < 3 or > 32 || code.Any(c => !(c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_'))
            || StoreIds is not { Length: > 0 and <= 100 } || StoreIds.Any(s => s == Guid.Empty) || StoreIds.Distinct().Count() != StoreIds.Length
            || StartsAt == default || EndsAt <= StartsAt || GlobalLimit is < 1 or > 1000000000
            || PerCustomerLimit < 1 || PerCustomerLimit > GlobalLimit || MinimumSpend < 0 || MinimumSpend > 999999999999999999m
            || MaximumDiscount <= 0 || MaximumDiscount > 999999999999999999m || FixedDiscount < 0 || FixedDiscount > MaximumDiscount
            || new[] { MinimumSpend, MaximumDiscount, FixedDiscount }.Any(n => n != decimal.Truncate(n))
            || !((FixedDiscount > 0 && BasisPoints == 0) || (FixedDiscount == 0 && BasisPoints is >= 1 and <= 10000))
            || ReservationSeconds is < 10 or > 600)
            throw new ArgumentException("Invalid campaign definition.");
    }
    public bool Eligible(Guid store, decimal gross, DateTimeOffset now) => Enabled && StoreIds.Contains(store)
        && now >= StartsAt && now < EndsAt && gross >= MinimumSpend && gross > 1 && gross == decimal.Truncate(gross);
    public decimal Discount(decimal gross)
    {
        if (gross <= 1 || gross > 999999999999999999m || gross != decimal.Truncate(gross)) throw new ArgumentException("Invalid VND subtotal.");
        // Current payment contracts require a positive receivable; free orders need a separate flow.
        var calculated = FixedDiscount > 0 ? FixedDiscount : decimal.Floor(gross * BasisPoints / 10000);
        return Math.Min(Math.Min(calculated, MaximumDiscount), gross - 1);
    }
}
