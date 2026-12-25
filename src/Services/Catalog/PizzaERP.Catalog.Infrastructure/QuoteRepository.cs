using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Text.Json;
using PizzaERP.Catalog.Application;
using PizzaERP.Catalog.Domain;
using PizzaERP.Infrastructure.Shared;

namespace PizzaERP.Catalog.Infrastructure;

public sealed class QuoteRepository(ISqlConnectionFactory connections, TenantContext tenant, TimeProvider clock) : IQuoteRepository
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public async Task<CatalogQuote> CreateAsync(Guid actor, QuoteRequest request, CancellationToken token)
    {
        if (request.Items is not { Length: > 0 and <= 100 } || request.Items.Any(i => i is null || i.VariantId < 1 || i.Quantity is < 1 or > 100)
            || request.Items.Select(i => i.VariantId).Distinct().Count() != request.Items.Length)
            throw new ValidationException("Supply 1–100 distinct variants with quantity 1–100.");
        await using var connection = await connections.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var lines = new List<QuoteLine>();
        // Stable acquisition order avoids deadlocks when two quotes contain the same variants.
        foreach (var item in request.Items.OrderBy(i => i.VariantId))
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT p.ProductId,p.ProductName,v.SizeName,v.CrustName,v.RimName,v.UnitPrice,p.RowVersion,v.RecipeVersion
                FROM Catalog.ProductVariants v JOIN Catalog.Products p ON p.ProductId=v.ProductId AND p.TenantId=v.TenantId
                JOIN Catalog.Categories c ON c.CategoryId=p.CategoryId AND c.TenantId=p.TenantId
                WHERE v.VariantId=@id AND v.IsActive=1 AND v.IsDeleted=0 AND p.IsActive=1 AND p.IsDeleted=0 AND c.IsActive=1 AND c.IsDeleted=0
                AND EXISTS(SELECT 1 FROM Catalog.ProductRecipes r WHERE r.VariantId=v.VariantId AND r.IsDeleted=0)
                """;
            var parameter = command.CreateParameter(); parameter.ParameterName = "@id"; parameter.Value = item.VariantId; command.Parameters.Add(parameter);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) throw new ValidationException("A variant is unavailable or has no published recipe.");
            var money = new Money(reader.GetDecimal(5), "VND");
            var version = Convert.ToBase64String((byte[])reader.GetValue(6));
            lines.Add(new(reader.GetInt32(0), item.VariantId, reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), money.Amount, item.Quantity, version, reader.GetGuid(7).ToString()));
        }
        var quote = new CatalogQuote(Guid.NewGuid(), tenant.RequireTenantId(), actor, clock.GetUtcNow().AddMinutes(2), "VND",
            lines.Sum(l => l.UnitPrice * l.Quantity), lines.ToArray());
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "INSERT Catalog.Quotes(Id,TenantId,ActorId,ExpiresAt,Document) VALUES(@id,@tenant,@actor,@expires,@document)";
        foreach (var (name, value) in new (string, object)[] { ("@id", quote.Id), ("@tenant", quote.TenantId), ("@actor", actor), ("@expires", quote.ExpiresAt), ("@document", JsonSerializer.Serialize(quote, Json)) })
        { var p = insert.CreateParameter(); p.ParameterName = name; p.Value = value; insert.Parameters.Add(p); }
        await insert.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
        return quote;
    }
    public async Task<CatalogQuote?> FindAsync(Guid actor, Guid id, CancellationToken token)
    {
        await using var connection = await connections.OpenConnectionAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Document FROM Catalog.Quotes WHERE Id=@id AND ActorId=@actor AND ExpiresAt>@now";
        foreach (var (name, value) in new (string, object)[] { ("@id", id), ("@actor", actor), ("@now", clock.GetUtcNow()) })
        { var p = command.CreateParameter(); p.ParameterName = name; p.Value = value; command.Parameters.Add(p); }
        return await command.ExecuteScalarAsync(token) is string json ? JsonSerializer.Deserialize<CatalogQuote>(json, Json) : null;
    }
}
