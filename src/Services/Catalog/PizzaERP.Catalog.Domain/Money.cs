namespace PizzaERP.Catalog.Domain;

public sealed record Money
{
    public decimal Amount { get; }
    public string Currency { get; }
    public Money(decimal amount, string currency)
    {
        if (amount < 0 || decimal.Round(amount, 2) != amount) throw new ArgumentOutOfRangeException(nameof(amount));
        if (currency != "VND") throw new ArgumentException("The current catalog price contract is VND.", nameof(currency));
        Amount = amount;
        Currency = currency;
    }
}
