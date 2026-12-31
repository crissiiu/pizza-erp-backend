using Microsoft.AspNetCore.DataProtection;
using PizzaERP.Notification.Application;
namespace PizzaERP.Notification.Infrastructure;

public sealed class RecipientProtector(IDataProtectionProvider provider) : IRecipientProtector
{
    private IDataProtector For(Guid tenant, Guid actor) => provider.CreateProtector("PizzaERP.Notification.Recipient.v1", tenant.ToString("N"), actor.ToString("N"));
    public string Protect(Guid tenant, Guid actor, string email) => For(tenant, actor).Protect(email);
    public string Unprotect(Guid tenant, Guid actor, string value) => For(tenant, actor).Unprotect(value);
}
