using System.Data.Common;

namespace PizzaERP.Infrastructure.Shared;

public interface ISqlConnectionFactory
{
    Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default);
}
