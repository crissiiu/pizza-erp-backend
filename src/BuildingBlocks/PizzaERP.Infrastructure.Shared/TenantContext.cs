namespace PizzaERP.Infrastructure.Shared;

// One scoped context per request/job. Never register as singleton.
public sealed class TenantContext
{
    public Guid? TenantId { get; private set; }
    public string? ConnectionName { get; private set; }
    public void Initialize(Guid tenantId, string connectionName)
    {
        if (TenantId.HasValue) throw new InvalidOperationException("Tenant scope is already initialized.");
        TenantId = tenantId;
        ConnectionName = connectionName;
    }
    public Guid RequireTenantId() => TenantId ?? throw new InvalidOperationException("A verified tenant scope is required.");
}
