using System.Data;
using System.Data.Common;
using System.Text;
using System.Text.Json;
using PizzaERP.Infrastructure.Shared;
using PizzaERP.Modules.Catalog.Application.Products;

namespace PizzaERP.Modules.Catalog.Infrastructure;

public sealed class InvalidProductCursorException() : Exception("Cursor sản phẩm không hợp lệ.");

public sealed class ProductReadRepository(ISqlConnectionFactory connectionFactory) : IProductReadRepository
{
    private sealed record ProductCursor(string ProductName, int ProductId, string? Category = null, int? CategoryId = null, bool IncludeDescendants = false);

    public async Task<OffsetPage<ProductListItem>> GetOffsetPageAsync(
        ProductOffsetQuery query,
        CancellationToken cancellationToken)
    {
        await using var connection = connectionFactory.CreateConnection();
        await connection.OpenAsync(cancellationToken);

        await using var command = connection.CreateCommand();
        command.CommandText = "Catalog.GetProductsOffset";
        command.CommandType = CommandType.StoredProcedure;
        AddParameter(command, "@Category", query.Category);
        AddParameter(command, "@Page", query.Page);
        AddParameter(command, "@PageSize", query.PageSize);
        AddParameter(command, "@CategoryId", query.CategoryId);
        AddParameter(command, "@IncludeDescendants", query.IncludeDescendants);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("Stored procedure không trả về TotalCount.");

        var totalCount = Convert.ToInt64(reader.GetValue(0));
        if (!await reader.NextResultAsync(cancellationToken))
            throw new InvalidOperationException("Stored procedure không trả về danh sách sản phẩm.");

        var products = new List<ProductListItem>();
        while (await reader.ReadAsync(cancellationToken))
            products.Add(ReadProduct(reader));

        var totalPages = query.PageSize == 0
            ? 0
            : (int)Math.Ceiling(totalCount / (double)query.PageSize);

        return new OffsetPage<ProductListItem>(
            products, query.Page, query.PageSize, totalCount, totalPages);
    }

    public async Task<CursorPage<ProductListItem>> GetCursorPageAsync(
        ProductCursorQuery query,
        CancellationToken cancellationToken)
    {
        var cursor = DecodeCursor(query.Cursor);
        if (cursor is not null && (cursor.Category != query.Category || cursor.CategoryId != query.CategoryId || cursor.IncludeDescendants != query.IncludeDescendants))
            throw new InvalidProductCursorException();

        await using var connection = connectionFactory.CreateConnection();
        await connection.OpenAsync(cancellationToken);

        await using var command = connection.CreateCommand();
        command.CommandText = "Catalog.GetProductsCursor";
        command.CommandType = CommandType.StoredProcedure;
        AddParameter(command, "@Category", query.Category);
        AddParameter(command, "@CursorProductName", cursor?.ProductName);
        AddParameter(command, "@CursorProductId", cursor?.ProductId);
        AddParameter(command, "@Limit", query.Limit);
        AddParameter(command, "@CategoryId", query.CategoryId);
        AddParameter(command, "@IncludeDescendants", query.IncludeDescendants);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var products = new List<ProductListItem>();
        var cursorRows = new List<ProductCursor>();
        while (await reader.ReadAsync(cancellationToken))
        {
            products.Add(ReadProduct(reader));
            cursorRows.Add(new ProductCursor(
                reader.GetString(reader.GetOrdinal("ProductName")),
                reader.GetInt32(reader.GetOrdinal("ProductId")), query.Category, query.CategoryId, query.IncludeDescendants));
        }

        var hasMore = products.Count > query.Limit;
        if (hasMore)
        {
            products.RemoveAt(products.Count - 1);
            cursorRows.RemoveAt(cursorRows.Count - 1);
        }

        var nextCursor = hasMore && cursorRows.Count > 0
            ? EncodeCursor(cursorRows[^1])
            : null;

        return new CursorPage<ProductListItem>(products, nextCursor, hasMore);
    }

    private static ProductListItem ReadProduct(DbDataReader reader) => new(
        reader.GetInt32(reader.GetOrdinal("ProductId")),
        reader.GetString(reader.GetOrdinal("ProductCode")),
        reader.GetString(reader.GetOrdinal("ProductName")),
        reader.GetString(reader.GetOrdinal("Category")),
        ReadNullableString(reader, "Description"),
        ReadNullableString(reader, "MainImageUrl"),
        reader.GetBoolean(reader.GetOrdinal("IsKitchenItem")),
        ReadOptionalDecimal(reader, "StartingPrice"),
        Array.Empty<ProductVariantItem>());

    private static string? ReadNullableString(DbDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static decimal? ReadOptionalDecimal(DbDataReader reader, string name)
    {
        for (var ordinal = 0; ordinal < reader.FieldCount; ordinal++)
        {
            if (string.Equals(reader.GetName(ordinal), name, StringComparison.OrdinalIgnoreCase))
                return reader.IsDBNull(ordinal) ? null : reader.GetDecimal(ordinal);
        }
        return null;
    }

    private static void AddParameter(DbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

    private static ProductCursor? DecodeCursor(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;

        try
        {
            var base64 = token.Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
            var cursor = JsonSerializer.Deserialize<ProductCursor>(json);
            return cursor is { ProductName.Length: > 0, ProductId: > 0 }
                ? cursor
                : throw new InvalidProductCursorException();
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            throw new InvalidProductCursorException();
        }
    }

    private static string EncodeCursor(ProductCursor cursor)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(cursor);
        return Convert.ToBase64String(json)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }
}
