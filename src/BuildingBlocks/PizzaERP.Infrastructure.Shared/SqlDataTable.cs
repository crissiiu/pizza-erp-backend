using System.Data;
using System.Reflection;

namespace PizzaERP.Infrastructure.Shared;

public static class SqlDataTable
{
    public static DataTable From<T>(IEnumerable<T> rows, params string[] propertyOrder)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var properties = typeof(T).GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0).ToArray();
        if (propertyOrder.Length > 0)
            properties = propertyOrder.Select(name => properties.FirstOrDefault(p => p.Name == name)
                ?? throw new ArgumentException($"Property '{name}' was not found on {typeof(T).Name}.")).ToArray();

        var table = new DataTable();
        foreach (var property in properties)
        {
            var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            table.Columns.Add(property.Name, type.IsEnum ? Enum.GetUnderlyingType(type) : type);
        }
        foreach (var item in rows)
        {
            var values = properties.Select(p =>
            {
                var value = p.GetValue(item);
                return value is Enum e ? Convert.ChangeType(e, Enum.GetUnderlyingType(e.GetType())) : value ?? DBNull.Value;
            }).ToArray();
            table.Rows.Add(values);
        }
        return table;
    }
}
