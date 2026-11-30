using System.Data.Common;

namespace PizzaERP.Infrastructure.Shared;

public interface ISqlConnectionFactory
{
    DbConnection CreateConnection();
}
