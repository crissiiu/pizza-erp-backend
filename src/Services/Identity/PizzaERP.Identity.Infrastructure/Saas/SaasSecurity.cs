using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using PizzaERP.Infrastructure.Shared;

namespace PizzaERP.Identity.Infrastructure.Saas;

public sealed class SaasApiException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}
public static class SaasPermissions
{
    public static readonly string[] All = ["catalog.read", "catalog.write", "tenant.users", "tenant.stores", "tenant.config", "sample.read", "sample.write", "store.read", "store.write", "inventory.read", "inventory.write", "ordering.checkout", "ordering.delivery", "payment.cod.read", "payment.cod.read.all", "payment.cod.collect", "payment.cod.refund", "kitchen.read", "kitchen.operate", "kitchen.manage", "customer.self", "customer.read", "customer.write", "customer.loyalty", "customer.export", "customer.anonymize", "promotion.use", "promotion.read", "promotion.manage", "notification.read", "notification.manage", "notification.templates", "reporting.read", "reporting.rebuild"];
    public static string[] For(Membership member) => member.Role == "owner" ? All : member.Role == "reader"
        ? ["catalog.read", "sample.read", "store.read", "inventory.read"] : JsonSerializer.Deserialize<string[]>(member.PermissionsJson) ?? [];
    public static string[] Features(Tenant tenant) => JsonSerializer.Deserialize<string[]>(tenant.FeaturesJson) ?? [];
}
public sealed class ResolvedTenant
{
    public Tenant? Tenant { get; set; }
    public bool IsPlatform { get; set; }
}
public sealed class TenantResolutionMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext http, SaasDbContext db, ResolvedTenant resolved, TenantContext scope, IConfiguration config)
    {
        if (http.Request.Path.StartsWithSegments("/health")) { await next(http); return; }
        var host = http.Request.Host.Host.ToLowerInvariant().TrimEnd('.');
        if (host == config["Saas:PlatformHost"]?.ToLowerInvariant()) resolved.IsPlatform = true;
        else
        {
            resolved.Tenant = await (from d in db.Domains join t in db.Tenants on d.TenantId equals t.Id where d.Host == host select t)
                .AsNoTracking().SingleOrDefaultAsync(http.RequestAborted);
            if (resolved.Tenant is null) throw new SaasApiException(404, "tenant_not_found", "Unknown tenant host.");
            if (!resolved.Tenant.IsActive) throw new SaasApiException(403, "tenant_suspended", "Tenant is suspended.");
            scope.Initialize(resolved.Tenant.Id, resolved.Tenant.ConnectionName);
        }
        await next(http);
    }
}
public sealed class SessionCookieEvents(SaasDbContext db, ResolvedTenant resolved) : CookieAuthenticationEvents
{
    public override Task RedirectToLogin(RedirectContext<CookieAuthenticationOptions> c) { c.Response.StatusCode = 401; return Task.CompletedTask; }
    public override Task RedirectToAccessDenied(RedirectContext<CookieAuthenticationOptions> c) { c.Response.StatusCode = 403; return Task.CompletedTask; }
    public override async Task ValidatePrincipal(CookieValidatePrincipalContext c)
    {
        if (!Guid.TryParse(c.Principal?.FindFirstValue("sid"), out var sid)) { c.RejectPrincipal(); return; }
        var session = await db.Sessions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == sid, c.HttpContext.RequestAborted);
        if (session is null || session.Revoked || session.ExpiresAt <= DateTimeOffset.UtcNow ||
            (session.TenantId != resolved.Tenant?.Id && !c.HttpContext.Request.Path.StartsWithSegments("/connect/logout")))
        { c.RejectPrincipal(); return; }
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == session.UserId, c.HttpContext.RequestAborted);
        if (user is null || !user.IsActive || user.SecurityStamp != session.SecurityStamp || (resolved.IsPlatform && !user.IsPlatformAdmin)) { c.RejectPrincipal(); return; }
        if (session.TenantId is Guid tenantId && !await db.Memberships.AnyAsync(x => x.TenantId == tenantId && x.UserId == session.UserId && x.IsActive, c.HttpContext.RequestAborted)) c.RejectPrincipal();
    }
}
public sealed record PermissionRequirement(string Permission) : IAuthorizationRequirement;
public sealed class TenantPermissionHandler(SaasDbContext db, ResolvedTenant resolved) : AuthorizationHandler<PermissionRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, PermissionRequirement requirement)
    {
        if (context.User.Identity?.IsAuthenticated != true || !Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return;
        if (requirement.Permission == "platform")
        {
            if (resolved.IsPlatform && context.User.HasClaim("platform", "true") && context.User.HasClaim("mfa", "true")) context.Succeed(requirement);
            return;
        }
        if (resolved.Tenant is not { } tenant) return;
        var membership = await db.Memberships.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenant.Id && x.UserId == userId && x.IsActive);
        if (membership is null || !SaasPermissions.For(membership).Contains(requirement.Permission)) return;
        var feature = requirement.Permission.StartsWith("catalog.") ? "catalog" : requirement.Permission.StartsWith("sample.") ? "sample" : null;
        if (feature is not null && !SaasPermissions.Features(tenant).Contains(feature)) return;
        context.Succeed(requirement);
    }
}
public sealed class SessionService(SaasDbContext db, UserManager<SaasUser> users)
{
    public async Task SignInAsync(HttpContext http, SaasUser user, Guid? tenantId, bool mfa)
    {
        var session = new UserSession { UserId = user.Id, TenantId = tenantId, SecurityStamp = user.SecurityStamp!, MfaVerified = mfa, ExpiresAt = DateTimeOffset.UtcNow.AddHours(8) };
        db.Sessions.Add(session);
        await db.SaveChangesAsync(http.RequestAborted);
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user.Id.ToString()), new(ClaimTypes.Name, user.Email!), new("sid", session.Id.ToString()), new("mfa", mfa ? "true" : "false") };
        if (tenantId.HasValue) claims.Add(new("tenant", tenantId.ToString()!));
        else if (user.IsPlatformAdmin) claims.Add(new("platform", "true"));
        await http.SignInAsync("Saas", new ClaimsPrincipal(new ClaimsIdentity(claims, "Saas")), new AuthenticationProperties { IsPersistent = false, ExpiresUtc = session.ExpiresAt });
    }
    public async Task<SaasUser> CurrentAsync(ClaimsPrincipal principal) => await users.FindByIdAsync(principal.FindFirstValue(ClaimTypes.NameIdentifier)!) ?? throw new SaasApiException(401, "session_invalid", "Sign in again.");
}
