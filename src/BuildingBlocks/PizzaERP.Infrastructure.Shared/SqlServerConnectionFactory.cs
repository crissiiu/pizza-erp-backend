using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace PizzaERP.Infrastructure.Shared;

public sealed class SqlServerConnectionFactory(IConfiguration configuration, TenantContext tenant) : ISqlConnectionFactory
{
    public const string ConnectionStringName = "PizzaERP";

    public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
    {
        var tenantId = tenant.RequireTenantId();
        var connectionString = configuration.GetConnectionString(tenant.ConnectionName!);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                $"Connection string '{ConnectionStringName}' is not configured. " +
                "Set it with .NET User Secrets or the ConnectionStrings__PizzaERP environment variable.");
        }

        var connection = new SqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                IF OBJECT_ID(N'Security.TenantAccess', N'IF') IS NULL
                   OR NOT EXISTS (SELECT 1 FROM sys.security_policies WHERE name=N'TenantPolicy' AND is_enabled=1)
                    THROW 51000, 'Tenant isolation migration is required.', 1;
                EXEC sys.sp_set_session_context @key=N'TenantId', @value=@TenantId;
                """;
            command.Parameters.AddWithValue("@TenantId", tenantId);
            await command.ExecuteNonQueryAsync(cancellationToken);
            return connection;
        }
        catch { await connection.DisposeAsync(); throw; }
    }
}
