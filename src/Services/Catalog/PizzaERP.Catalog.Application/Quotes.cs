namespace PizzaERP.Catalog.Application;

public sealed record QuoteItem(int VariantId, int Quantity);
public sealed record QuoteRequest(QuoteItem[] Items);
public sealed record QuoteLine(int ProductId, int VariantId, string ProductName, string? SizeName, string? CrustName,
    string? RimName, decimal UnitPrice, int Quantity, string ProductVersion, string RecipeVersion);
public sealed record CatalogQuote(Guid Id, Guid TenantId, Guid ActorId, DateTimeOffset ExpiresAt, string Currency,
    decimal Total, QuoteLine[] Lines);
public interface IQuoteRepository
{
    Task<CatalogQuote> CreateAsync(Guid actor, QuoteRequest request, CancellationToken token);
    Task<CatalogQuote?> FindAsync(Guid actor, Guid id, CancellationToken token);
}
