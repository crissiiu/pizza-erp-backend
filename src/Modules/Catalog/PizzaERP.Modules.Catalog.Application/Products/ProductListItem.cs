namespace PizzaERP.Modules.Catalog.Application.Products
{
    public sealed record ProductListItem(
        int ProductId,
        string ProductCode,
        string ProductName,
        string Category,
        string? Description,
        string? MainImageUrl,
        bool IsKitchenItem,
        decimal? StartingPrice,
        IReadOnlyList<ProductVariantItem> Variants);

    public sealed record ProductVariantItem(
        int VariantId,
        string SkuCode,
        string? SizeName,
        string? CrustName,
        string? RimName,
        decimal UnitPrice,
        bool IsActive);

    public sealed record OffsetPage<T>(
        IReadOnlyList<T> Items,
        int Page,
        int PageSize,
        long TotalCount,
        int TotalPages);

    public sealed record CursorPage<T>(
        IReadOnlyList<T> Items,
        string? NextCursor,
        bool HasMore);
}
