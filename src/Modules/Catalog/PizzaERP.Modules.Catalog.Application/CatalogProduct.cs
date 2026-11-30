namespace PizzaERP.Modules.Catalog.Application;

public sealed record CatalogProduct(int ProductId, string ProductCode, string ProductName, string Category,
    string? Description, string? MainImageUrl, bool IsKitchenItem, bool IsActive,
    IReadOnlyList<CatalogVariant> Variants);

public sealed record CatalogVariant(int VariantId, string SkuCode, string? SizeName, string? CrustName,
    string? RimName, decimal UnitPrice, bool IsActive);
