using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace PizzaERP.Infrastructure.Shared;

public sealed class SqlServerConnectionFactory(IConfiguration configuration) : ISqlConnectionFactory
{
    public const string ConnectionStringName = "PizzaERP";

    public DbConnection CreateConnection()
    {
        var connectionString = configuration.GetConnectionString(ConnectionStringName);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                $"Connection string '{ConnectionStringName}' is not configured. " +
                "Set it with .NET User Secrets or the ConnectionStrings__PizzaERP environment variable.");
        }

        return new SqlConnection(connectionString);
    }
}
