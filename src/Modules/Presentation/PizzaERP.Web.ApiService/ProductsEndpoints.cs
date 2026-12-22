using Microsoft.AspNetCore.Mvc;
using PizzaERP.Modules.Catalog.Application.Products;

public static class ProductsEndpoints
{
    public static IEndpointRouteBuilder MapCatalogProductEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/catalog/products").RequireAuthorization("catalog.read");
        group.MapGet("/offset", GetOffsetPageAsync);
        group.MapGet("/cursor", GetCursorPageAsync);
        return endpoints;
    }

    private static async Task<IResult> GetOffsetPageAsync(
        IProductReadRepository repository,
        string? category,
        int? page,
        int? pageSize,
        int? categoryId,
        bool? includeDescendants,
        CancellationToken cancellationToken)
    {
        if (!TryNormalizeCategory(category, out var normalizedCategory))
            return ApiNotifications.Error(NotificationCode.InvalidCategory);

        if (categoryId <= 0 || (categoryId.HasValue && normalizedCategory is not null) || (includeDescendants == true && !categoryId.HasValue))
            return ApiNotifications.Error(NotificationCode.InvalidCategoryFilter);
        var currentPage = page ?? 1;
        var currentPageSize = pageSize ?? 10;
        if (currentPage < 1)
            return ApiNotifications.Error(NotificationCode.InvalidPage);
        if (currentPageSize is < 1 or > 20)
            return ApiNotifications.Error(NotificationCode.InvalidPageSize);
        if (currentPage > int.MaxValue / currentPageSize)
            return ApiNotifications.Error(NotificationCode.InvalidPage);

        var result = await repository.GetOffsetPageAsync(
            new ProductOffsetQuery(normalizedCategory, currentPage, currentPageSize, categoryId, includeDescendants ?? false),
            cancellationToken);
        return ApiNotifications.Success(result);
    }

    private static async Task<IResult> GetCursorPageAsync(
        IProductReadRepository repository,
        string? category,
        string? cursor,
        int? limit,
        int? categoryId,
        bool? includeDescendants,
        CancellationToken cancellationToken)
    {
        if (!TryNormalizeCategory(category, out var normalizedCategory))
            return ApiNotifications.Error(NotificationCode.InvalidCategory);

        if (categoryId <= 0 || (categoryId.HasValue && normalizedCategory is not null) || (includeDescendants == true && !categoryId.HasValue))
            return ApiNotifications.Error(NotificationCode.InvalidCategoryFilter);
        var currentLimit = limit ?? 10;
        if (currentLimit is < 1 or > 100)
            return ApiNotifications.Error(NotificationCode.InvalidLimit);
        if (cursor is { Length: > 512 })
            return ApiNotifications.Error(NotificationCode.InvalidCursor);

        var result = await repository.GetCursorPageAsync(
            new ProductCursorQuery(normalizedCategory, cursor, currentLimit, categoryId, includeDescendants ?? false),
            cancellationToken);
        return ApiNotifications.Success(result);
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

}
