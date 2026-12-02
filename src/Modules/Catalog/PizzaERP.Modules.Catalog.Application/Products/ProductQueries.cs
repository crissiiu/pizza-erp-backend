namespace PizzaERP.Modules.Catalog.Application.Products
{
    public sealed record ProductOffsetQuery(
        string? Category,
        int Page,
        int PageSize);

    public sealed record ProductCursorQuery(
        string? Category,
        string? Cursor,
        int Limit);
}
