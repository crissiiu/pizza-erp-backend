using System.Data;
using System.Text.Json;
using PizzaERP.Infrastructure.Shared;
using PizzaERP.Modules.Catalog.Application;

namespace PizzaERP.Modules.Catalog.Infrastructure;

public sealed class CatalogManagementRepository(ISqlConnectionFactory connectionFactory) : ICatalogManagementRepository
{
    public async Task<CatalogDocument?> GetAsync(string resource, int id, CancellationToken cancellationToken)
    {
        await using var connection = connectionFactory.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "Catalog.GetManagementDocument";
        command.CommandType = CommandType.StoredProcedure;
        Add(command, "@Resource", resource); Add(command, "@Id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new CatalogDocument(JsonSerializer.Deserialize<JsonElement>(reader.GetString(0)), (byte[])reader.GetValue(1));
    }

    public async Task<JsonElement> GetTreeAsync(CancellationToken cancellationToken)
    {
        await using var connection = connectionFactory.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CategoryId, ParentCategoryId, CategoryCode, CategoryName, SortOrder, IsActive FROM Catalog.Categories WHERE IsDeleted=0 ORDER BY SortOrder, CategoryName, CategoryId";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var nodes = new List<CategoryNode>();
        while (await reader.ReadAsync(cancellationToken))
            nodes.Add(new(reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4), reader.GetBoolean(5)));
        var lookup = nodes.ToDictionary(node => node.CategoryId);
        foreach (var node in nodes.Where(node => node.ParentCategoryId.HasValue))
            lookup[node.ParentCategoryId!.Value].Children.Add(node);
        return JsonSerializer.SerializeToElement(nodes.Where(node => node.ParentCategoryId is null), new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    public async Task<int> SaveAsync(string resource, int? id, object input, byte[]? version, CancellationToken cancellationToken)
    {
        if (input is CategoryInput category) input = category.Normalize();
        return Convert.ToInt32(await ExecuteAsync(resource, id, JsonSerializer.Serialize(input), version, false, cancellationToken));
    }

    public async Task DeleteAsync(string resource, int id, byte[] version, CancellationToken cancellationToken)
        => _ = await ExecuteAsync(resource, id, null, version, true, cancellationToken);

    private async Task<object?> ExecuteAsync(string resource, int? id, string? payload, byte[]? version, bool delete, CancellationToken cancellationToken)
    {
        await using var connection = connectionFactory.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = resource == "products" ? "Catalog.SaveProduct" : "Catalog.SaveCategory";
        command.CommandType = CommandType.StoredProcedure;
        Add(command, "@Id", id); Add(command, "@Payload", payload); Add(command, "@Version", version); Add(command, "@Delete", delete);
        return await command.ExecuteScalarAsync(cancellationToken);
    }

    private static void Add(System.Data.Common.DbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.Value = value ?? DBNull.Value;
        if (name == "@Version") { parameter.DbType = DbType.Binary; parameter.Size = 8; }
        if (name == "@Payload") { parameter.DbType = DbType.String; parameter.Size = -1; }
        command.Parameters.Add(parameter);
    }

    private sealed record CategoryNode(int CategoryId, int? ParentCategoryId, string CategoryCode, string CategoryName, int SortOrder, bool IsActive)
    {
        public List<CategoryNode> Children { get; } = [];
    }
}
