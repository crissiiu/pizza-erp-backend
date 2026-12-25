using Microsoft.Data.SqlClient;
using PizzaERP.Messaging.Kafka;

namespace PizzaERP.Store.Infrastructure;

public static class StoreDatabase
{
    public static void RequireDatabase(string connectionString, string expectedDatabase)
    {
        var name = new SqlConnectionStringBuilder(connectionString).InitialCatalog;
        if (name != expectedDatabase || !name.StartsWith("PizzaERP_Store", StringComparison.Ordinal))
            throw new InvalidOperationException("Explicit PizzaERP_Store database required; never initialize legacy DB.");
    }

    public static async Task InitializeAsync(string connectionString, string expectedDatabase, CancellationToken token = default)
    {
        RequireDatabase(connectionString, expectedDatabase);
        await new MessageStore(connectionString).InitializeAsync(token);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var command = new SqlCommand("""
            IF SCHEMA_ID('Store') IS NULL EXEC('CREATE SCHEMA Store');
            IF OBJECT_ID('Store.Branches') IS NULL
            CREATE TABLE Store.Branches(
                TenantId uniqueidentifier NOT NULL, Id uniqueidentifier NOT NULL,
                StoreNumber int IDENTITY(1,1) NOT NULL, Code nvarchar(40) NOT NULL,
                Version bigint NOT NULL, Snapshot nvarchar(max) NOT NULL,
                VerifiedAt datetimeoffset NOT NULL,
                CONSTRAINT PK_StoreBranches PRIMARY KEY(TenantId,Id),
                CONSTRAINT UQ_StoreNumber UNIQUE(TenantId,StoreNumber),
                CONSTRAINT UQ_StoreCode UNIQUE(TenantId,Code),
                CONSTRAINT CK_StoreSnapshot CHECK(ISJSON(Snapshot)=1 AND Version>0));
            """, connection);
        await command.ExecuteNonQueryAsync(token);
    }
}
