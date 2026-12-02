using Microsoft.AspNetCore.Mvc;
using PizzaERP.Modules.Catalog.Application.Products;

public static class ProductsEndpoints
{
    public static IEndpointRouteBuilder MapCatalogProductEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/catalog/products");
        group.MapGet("/offset", GetOffsetPageAsync);
        group.MapGet("/cursor", GetCursorPageAsync);
        return endpoints;
    }

    private static async Task<IResult> GetOffsetPageAsync(
        IProductReadRepository repository,
        string? category,
        int? page,
        int? pageSize,
        CancellationToken cancellationToken)
    {
        if (!TryNormalizeCategory(category, out var normalizedCategory))
            return BadRequest("InvalidCategory", "Category chỉ nhận PIZZA, SIDE, DRINK hoặc ALL.");

        var currentPage = page ?? 1;
        var currentPageSize = pageSize ?? 10;
        if (currentPage < 1)
            return BadRequest("InvalidPage", "Page phải lớn hơn hoặc bằng 1.");
        if (currentPageSize is < 1 or > 20)
            return BadRequest("InvalidPageSize", "PageSize phải nằm trong khoảng từ 1 đến 20.");
        if (currentPage > int.MaxValue / currentPageSize)
            return BadRequest("InvalidPage", "Page vượt quá giới hạn hỗ trợ.");

        var result = await repository.GetOffsetPageAsync(
            new ProductOffsetQuery(normalizedCategory, currentPage, currentPageSize),
            cancellationToken);
        return Results.Ok(result);
    }

    private static async Task<IResult> GetCursorPageAsync(
        IProductReadRepository repository,
        string? category,
        string? cursor,
        int? limit,
        CancellationToken cancellationToken)
    {
        if (!TryNormalizeCategory(category, out var normalizedCategory))
            return BadRequest("InvalidCategory", "Category chỉ nhận PIZZA, SIDE, DRINK hoặc ALL.");

        var currentLimit = limit ?? 10;
        if (currentLimit is < 1 or > 100)
            return BadRequest("InvalidLimit", "Limit phải nằm trong khoảng từ 1 đến 100.");
        if (cursor is { Length: > 512 })
            return BadRequest("InvalidCursor", "Cursor không hợp lệ.");

        var result = await repository.GetCursorPageAsync(
            new ProductCursorQuery(normalizedCategory, cursor, currentLimit),
            cancellationToken);
        return Results.Ok(result);
    }

    private static bool TryNormalizeCategory(string? category, out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(category) ||
            string.Equals(category, "ALL", StringComparison.OrdinalIgnoreCase))
            return true;

        var value = category.Trim().ToUpperInvariant();
        if (value is not ("PIZZA" or "SIDE" or "DRINK"))
            return false;

        normalized = value;
        return true;
    }

    private static IResult BadRequest(string title, string detail) =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: title, detail: detail);
}