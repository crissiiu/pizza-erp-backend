using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text;

namespace PizzaERP.Modules.Catalog.Application;

public sealed record IngredientInput(int IngredientId, decimal QuantityRequired);
public sealed record VariantInput(int? VariantId, string SkuCode, string? SizeName, string? CrustName,
    string? RimName, decimal UnitPrice, bool IsActive, IngredientInput[] Ingredients);
public sealed record ProductInput(string ProductCode, string ProductName, int CategoryId, string? Description,
    string? MainImageUrl, bool IsKitchenItem, bool IsActive, VariantInput[] Variants)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ProductCode) || ProductCode.Length > 30 || ProductCode.Any(character => character > 127) ||
            string.IsNullOrWhiteSpace(ProductName) || ProductName.Length > 150 || CategoryId < 1 ||
            Description?.Length > 500 || MainImageUrl?.Length > 500 ||
            Variants is null || Variants.Length == 0 || !Variants.Any(variant => variant is not null && variant.IsActive))
            throw new ValidationException("Product code, name, category and at least one active variant are required.");
        if (Variants.Any(variant => variant is null)) throw new ValidationException("Variant cannot be null.");
        if (Variants.Where(variant => variant.VariantId.HasValue).GroupBy(variant => variant.VariantId).Any(group => group.Count() > 1) ||
            Variants.GroupBy(variant => variant.SkuCode?.Trim(), StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
            throw new ValidationException("Duplicate variant ID or SKU.");
        foreach (var variant in Variants)
        {
            if (variant.VariantId <= 0 || string.IsNullOrWhiteSpace(variant.SkuCode) || variant.SkuCode.Length > 40 ||
                variant.SkuCode.Any(character => character > 127) || variant.SizeName?.Length > 30 || variant.CrustName?.Length > 50 ||
                variant.RimName?.Length > 50 || variant.UnitPrice < 0 || variant.UnitPrice >= 10000000000000000m ||
                decimal.Round(variant.UnitPrice, 2) != variant.UnitPrice || variant.Ingredients is null ||
                (variant.IsActive && variant.Ingredients.Length == 0) ||
                variant.Ingredients.Any(ingredient => ingredient is null || ingredient.IngredientId < 1 || ingredient.QuantityRequired <= 0 ||
                    ingredient.QuantityRequired >= 1000000000000000m || decimal.Round(ingredient.QuantityRequired, 3) != ingredient.QuantityRequired) ||
                variant.Ingredients.GroupBy(ingredient => ingredient.IngredientId).Any(group => group.Count() > 1))
                throw new ValidationException("Invalid variant, price or ingredient quantities.");
        }
    }
}

public sealed record CategoryInput(string CategoryCode, string CategoryName, int? ParentCategoryId, int SortOrder, bool IsActive)
{
    public CategoryInput Normalize()
    {
        var normalized = this with
        {
            CategoryCode = NormalizeWhitespace(CategoryCode).ToUpperInvariant(),
            CategoryName = NormalizeWhitespace(CategoryName)
        };
        normalized.Validate();
        return normalized;
    }

    private static string NormalizeWhitespace(string? value)
    {
        try
        {
            return string.Join(" ", (value ?? "").Normalize(NormalizationForm.FormC)
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }
        catch (ArgumentException)
        {
            throw new ValidationException("Invalid category Unicode text.");
        }
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(CategoryCode) || CategoryCode.Length > 20 || CategoryCode.Any(character => character < 32 || character > 126) ||
            string.IsNullOrWhiteSpace(CategoryName) || CategoryName.Length > 150 || ParentCategoryId <= 0 || SortOrder < 0)
            throw new ValidationException("Invalid category code, name, parent or sort order.");
    }
}

public sealed record CatalogDocument(JsonElement Data, byte[] Version);
public interface ICatalogManagementRepository
{
    Task<CatalogDocument?> GetAsync(string resource, int id, CancellationToken cancellationToken);
    Task<JsonElement> GetTreeAsync(CancellationToken cancellationToken);
    Task<int> SaveAsync(string resource, int? id, object input, byte[]? version, CancellationToken cancellationToken);
    Task DeleteAsync(string resource, int id, byte[] version, CancellationToken cancellationToken);
}
