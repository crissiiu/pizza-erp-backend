using System.ComponentModel.DataAnnotations;
using PizzaERP.Modules.Catalog.Application;

public static class CatalogManagementEndpoints
{
    public static IEndpointRouteBuilder MapCatalogManagementEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var products = endpoints.MapGroup("/api/catalog/products").RequireAuthorization("catalog.read");
        var categories = endpoints.MapGroup("/api/catalog/categories").RequireAuthorization("catalog.read");
        categories.MapGet("/tree", async (ICatalogManagementRepository repository, CancellationToken token) => ApiNotifications.Success(await repository.GetTreeAsync(token)));
        foreach (var resource in new[] { "products", "categories" })
        {
            var group = resource == "products" ? products : categories;
            group.MapGet("/{id:int}", async (int id, HttpContext context, ICatalogManagementRepository repository, CancellationToken token) =>
                await Detail(resource, id, context, repository, token));
            group.MapDelete("/{id:int}", async (int id, HttpContext context, ICatalogManagementRepository repository, CancellationToken token) =>
            {
                var version = ReadVersion(context);
                await repository.DeleteAsync(resource, id, version, token);
                return ApiNotifications.Success(null, NotificationCode.Deleted);
            }).RequireAuthorization("catalog.write");
        }
        products.MapPost("/", async (ProductInput input, HttpContext context, ICatalogManagementRepository repository, CancellationToken token) =>
        {
            input.Validate();
            if (input.Variants.Any(variant => variant.VariantId.HasValue)) throw new ValidationException("New variants must not have IDs.");
            var id = await repository.SaveAsync("products", null, input, null, token);
            return await Created("products", id, context, repository, token);
        }).RequireAuthorization("catalog.write");
        products.MapPut("/{id:int}", async (int id, ProductInput input, HttpContext context, ICatalogManagementRepository repository, CancellationToken token) =>
        {
            input.Validate(); await repository.SaveAsync("products", id, input, ReadVersion(context), token);
            return await Detail("products", id, context, repository, token, NotificationCode.Updated);
        }).RequireAuthorization("catalog.write");
        categories.MapPost("/", async (CategoryInput input, HttpContext context, ICatalogManagementRepository repository, CancellationToken token) =>
        {
            input = input.Normalize(); var id = await repository.SaveAsync("categories", null, input, null, token);
            return await Created("categories", id, context, repository, token);
        }).RequireAuthorization("catalog.write");
        categories.MapPut("/{id:int}", async (int id, CategoryInput input, HttpContext context, ICatalogManagementRepository repository, CancellationToken token) =>
        {
            input = input.Normalize(); await repository.SaveAsync("categories", id, input, ReadVersion(context), token);
            return await Detail("categories", id, context, repository, token, NotificationCode.Updated);
        }).RequireAuthorization("catalog.write");
        return endpoints;
    }

    private static byte[] ReadVersion(HttpContext context)
    {
        var header = context.Request.Headers.IfMatch.ToString();
        if (string.IsNullOrEmpty(header)) throw new CatalogPreconditionException(428);
        if (header.Length < 2 || header[0] != '"' || header[^1] != '"') throw new ValidationException("Invalid If-Match.");
        try { var version = Convert.FromBase64String(header[1..^1]); return version.Length == 8 ? version : throw new ValidationException("Invalid ETag."); }
        catch (FormatException) { throw new ValidationException("Invalid ETag."); }
    }

    private static async Task<IResult> Detail(string resource, int id, HttpContext context, ICatalogManagementRepository repository, CancellationToken token, NotificationCode code = NotificationCode.Loaded)
    {
        var document = await repository.GetAsync(resource, id, token);
        if (document is null) return ApiNotifications.Error(NotificationCode.NotFound);
        context.Response.Headers.ETag = $"\"{Convert.ToBase64String(document.Version)}\"";
        return ApiNotifications.Success(document.Data, code);
    }

    private static async Task<IResult> Created(string resource, int id, HttpContext context, ICatalogManagementRepository repository, CancellationToken token)
    {
        var document = await repository.GetAsync(resource, id, token);
        if (document is null) return ApiNotifications.Error(NotificationCode.NotFound);
        context.Response.Headers.ETag = $"\"{Convert.ToBase64String(document.Version)}\"";
        return ApiNotifications.Success(document.Data, NotificationCode.Created, $"/api/catalog/{resource}/{id}");
    }
}

public sealed class CatalogPreconditionException(int status) : Exception("If-Match is required.")
{
    public int Status { get; } = status;
}
