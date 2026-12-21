namespace PizzaERP.Modules.Catalog.Application.Products
{
    public sealed record ProductOffsetQuery(
        string? Category,
        int Page,
        int PageSize, int? CategoryId = null, bool IncludeDescendants = false);

    public sealed record ProductCursorQuery(
        string? Category,
        string? Cursor,
        int Limit, int? CategoryId = null, bool IncludeDescendants = false);
}
