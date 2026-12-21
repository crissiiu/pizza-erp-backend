using System.Data;
using System.Data.Common;
using PizzaERP.Infrastructure.Shared;
using PizzaERP.Modules.Catalog.Application;

namespace PizzaERP.Modules.Catalog.Infrastructure;

public sealed class CatalogQueryService(ISqlConnectionFactory connectionFactory) : ICatalogQueryService
{
    public async Task<IReadOnlyList<CatalogProduct>> GetProductsAsync(bool activeOnly, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT p.ProductId, p.ProductCode, p.ProductName, p.Category, p.Description, p.MainImageUrl,
                   p.IsKitchenItem, p.IsActive,
                   v.VariantId, v.SkuCode, v.SizeName, v.CrustName, v.RimName, v.UnitPrice, v.IsActive AS VariantIsActive
            FROM Catalog.Products p
            LEFT JOIN Catalog.ProductVariants v ON v.ProductId = p.ProductId AND v.IsDeleted = 0 AND (@ActiveOnly = 0 OR v.IsActive = 1)
            WHERE p.IsDeleted = 0 AND (@ActiveOnly = 0 OR p.IsActive = 1)
            ORDER BY p.ProductName, v.VariantId;
            """;
        await using var connection = connectionFactory.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandType = CommandType.Text;
        var activeParameter = command.CreateParameter();
        activeParameter.ParameterName = "@ActiveOnly";
        activeParameter.Value = activeOnly;
        command.Parameters.Add(activeParameter);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<ProductRow>();
        while (await reader.ReadAsync(cancellationToken)) rows.Add(ReadRow(reader));
        return rows.GroupBy(row => new { row.ProductId, row.ProductCode, row.ProductName, row.Category, row.Description, row.MainImageUrl, row.IsKitchenItem, row.IsActive })
            .Select(group => new CatalogProduct(group.Key.ProductId, group.Key.ProductCode, group.Key.ProductName,
                group.Key.Category, group.Key.Description, group.Key.MainImageUrl, group.Key.IsKitchenItem, group.Key.IsActive,
                group.Where(row => row.VariantId.HasValue).Select(row => new CatalogVariant(row.VariantId!.Value,
                    row.SkuCode!, row.SizeName, row.CrustName, row.RimName, row.UnitPrice!.Value, row.VariantIsActive!.Value)).ToArray()))
            .ToArray();
    }

    private static ProductRow ReadRow(DbDataReader reader) => new()
    {
        ProductId = reader.GetInt32(0), ProductCode = reader.GetString(1), ProductName = reader.GetString(2),
        Category = reader.GetString(3), Description = reader.IsDBNull(4) ? null : reader.GetString(4),
        MainImageUrl = reader.IsDBNull(5) ? null : reader.GetString(5), IsKitchenItem = reader.GetBoolean(6),
        IsActive = reader.GetBoolean(7), VariantId = reader.IsDBNull(8) ? null : reader.GetInt32(8),
        SkuCode = reader.IsDBNull(9) ? null : reader.GetString(9), SizeName = reader.IsDBNull(10) ? null : reader.GetString(10),
        CrustName = reader.IsDBNull(11) ? null : reader.GetString(11), RimName = reader.IsDBNull(12) ? null : reader.GetString(12),
        UnitPrice = reader.IsDBNull(13) ? null : reader.GetDecimal(13), VariantIsActive = reader.IsDBNull(14) ? null : reader.GetBoolean(14)
    };

    private sealed class ProductRow
    {
        public int ProductId { get; init; }
        public string ProductCode { get; init; } = "";
        public string ProductName { get; init; } = "";
        public string Category { get; init; } = "";
        public string? Description { get; init; }
        public string? MainImageUrl { get; init; }
        public bool IsKitchenItem { get; init; }
        public bool IsActive { get; init; }
        public int? VariantId { get; init; }
        public string? SkuCode { get; init; }
        public string? SizeName { get; init; }
        public string? CrustName { get; init; }
        public string? RimName { get; init; }
        public decimal? UnitPrice { get; init; }
        public bool? VariantIsActive { get; init; }
    }
}
