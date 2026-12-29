using Microsoft.Data.SqlClient;
using PizzaERP.Messaging.Kafka;
namespace PizzaERP.Inventory.Infrastructure;
public static class InventoryDatabase
{
    public static void Require(string connection, string expected)
    {
        var name = new SqlConnectionStringBuilder(connection).InitialCatalog;
        if (string.IsNullOrEmpty(expected) || name != expected || !(name.StartsWith("PizzaERP_Inventory", StringComparison.Ordinal) || name.StartsWith("PizzaERP_StockTest_", StringComparison.Ordinal)))
            throw new InvalidOperationException("Explicit Inventory database required; legacy database forbidden.");
    }
    public static async Task InitializeAsync(string connection, string expected, CancellationToken token = default)
    {
        Require(connection, expected);
        await new MessageStore(connection).InitializeAsync(token);
        await using var c = new SqlConnection(connection); await c.OpenAsync(token);
        await ApplyAsync(c,token);
    }
    internal static async Task ApplyAsync(SqlConnection c,CancellationToken token)
    {
        // An existing stock balance cannot acquire a trustworthy ledger by silently adding empty tables.
        await using (var guard = new SqlCommand("IF OBJECT_ID('Inventory.Stock') IS NOT NULL AND OBJECT_ID('Inventory.Ledger') IS NULL SELECT COUNT_BIG(*) FROM Inventory.Stock ELSE SELECT CAST(0 AS bigint)", c))
            if ((long)(await guard.ExecuteScalarAsync(token))! != 0) throw new InvalidOperationException("Existing stock requires a reviewed opening-balance migration; automatic upgrade refused.");
        using var stream = typeof(InventoryDatabase).Assembly.GetManifestResourceStream("Inventory.Schema") ?? throw new InvalidOperationException("Missing Inventory schema.");
        using var reader = new StreamReader(stream);
        foreach (var batch in System.Text.RegularExpressions.Regex.Split(await reader.ReadToEndAsync(token), @"(?m)^\s*GO\s*$"))
        {
            await using var cmd = new SqlCommand(batch, c); await cmd.ExecuteNonQueryAsync(token);
        }
    }
}
