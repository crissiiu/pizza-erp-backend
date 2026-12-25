using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace PizzaERP.Catalog.Infrastructure;

public static class CatalogSchema
{
    public static async Task InitializeAsync(string connectionString, string expectedDatabase, Guid bootstrapTenant, CancellationToken token = default)
    {
        var connectionInfo = new SqlConnectionStringBuilder(connectionString);
        if (bootstrapTenant == Guid.Empty || connectionInfo.InitialCatalog != expectedDatabase || string.IsNullOrEmpty(expectedDatabase)
            || expectedDatabase is "master" or "model" or "msdb" or "tempdb" or "PizzaERP_DB")
            throw new InvalidOperationException("Explicit new Catalog database and bootstrap tenant are required.");
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(token);
        foreach (var name in new[] { "Baseline", "Management", "CategoryRules", "TenantIsolation", "Offset", "Cursor", "QuotesAndOutbox", "Dispatch" })
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("CatalogSchema." + name)
                ?? throw new InvalidOperationException("Missing schema resource: " + name);
            using var reader = new StreamReader(stream);
            var sql = await reader.ReadToEndAsync(token);
            // Only these two reviewed legacy listing scripts contain a fixed USE. No other database switch is accepted.
            if (name is "Offset" or "Cursor") sql = Regex.Replace(sql, @"(?im)^\s*USE\s+\[PizzaERP_DB\]\s*;?\s*$", "");
            if (Regex.IsMatch(sql, @"(?im)^\s*USE\s")) throw new InvalidOperationException("Database switching is forbidden.");
            sql = sql.Replace("$(LegacyTenantId)", bootstrapTenant.ToString());
            foreach (var batch in Regex.Split(sql, @"(?im)^\s*GO\s*\r?$").Where(b => !string.IsNullOrWhiteSpace(b)))
            {
                var reviewedBatch = batch;
                if (name == "Management" && Regex.IsMatch(batch, @"(?im)^CREATE OR ALTER PROCEDURE Catalog\.SaveProduct\s"))
                {
                    // The service wrapper owns the final transaction/outbox. INSERT EXEC would
                    // hide domain errors behind SQL 3915 when the legacy core rolls back.
                    reviewedBatch = reviewedBatch.Replace("@Delete bit=0 AS", "@Delete bit=0,@SavedId int=NULL OUTPUT AS");
                    reviewedBatch = Regex.Replace(reviewedBatch, @"\bSELECT\s+@Id\s*;", "SET @SavedId=@Id;");
                }
                await using var command = new SqlCommand(reviewedBatch, connection) { CommandTimeout = 120 };
                await command.ExecuteNonQueryAsync(token);
            }
        }
    }
}
