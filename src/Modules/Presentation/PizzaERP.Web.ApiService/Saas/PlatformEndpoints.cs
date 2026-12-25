using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using PizzaERP.Infrastructure.Shared;
using static PizzaERP.Web.ApiService.Saas.AuthEndpoints;
using PizzaERP.Modules.Identity.Infrastructure.Saas;

namespace PizzaERP.Web.ApiService.Saas;

public sealed record CreateTenantInput(string Slug, string Name, string OwnerEmail, string ConnectionName = "PizzaERP");
public sealed record ThemeInput(string Title, string PrimaryColor, string? LogoUrl);
public sealed record ConfigInput(int Version, ThemeInput Theme, bool SampleUppercase);
public sealed record SubscriptionInput(bool IsActive, string Plan, string[] Features);
public sealed record InviteInput(string Email, string Role, string[] Permissions, bool AllStores, int[] StoreIds);
public sealed record MembershipInput(bool IsActive, string Role, string[] Permissions, bool AllStores, int[] StoreIds);
public sealed record StoreInput(string StoreCode, string StoreName, string Address, string? Phone);

public static class PlatformEndpoints
{
    private static object Config(Tenant t) => new { tenantId = t.Id, t.Name, t.Slug, version = t.ConfigVersion, theme = JsonSerializer.Deserialize<JsonElement>(t.ThemeJson), rules = JsonSerializer.Deserialize<JsonElement>(t.RulesJson), features = SaasPermissions.Features(t) };
    private static void Audit(SaasDbContext db, HttpContext http, Guid? tenant, string action, string detail = "") => db.Audit.Add(new AuditEntry { TenantId = tenant, Actor = UserId(http).ToString(), Action = action, Detail = detail });
    private static void ValidateTheme(ConfigInput input)
    {
        Check(input.Theme is not null, 400, "invalid_theme", "Theme is required.");
        Check(input.Theme.Title is { Length: > 0 and <= 100 } && Regex.IsMatch(input.Theme.PrimaryColor ?? "", "^#[0-9a-fA-F]{6}$"), 400, "invalid_theme", "Title and a six-digit hex color are required.");
        Check(input.Theme.LogoUrl is null || (input.Theme.LogoUrl.Length <= 500 && Uri.TryCreate(input.Theme.LogoUrl, UriKind.Absolute, out var url) && url.Scheme == "https"), 400, "invalid_logo", "Logo URL must use HTTPS.");
    }
    private static async Task<object> InviteAsync(InviteInput input, Guid tenantId, HttpContext http, SaasDbContext db, UserManager<SaasUser> users, IDataProtectionProvider protection, IHostEnvironment env, bool owner = false)
    {
        Check(input.Email is { Length: > 0 and <= 254 } && new EmailAddressAttribute().IsValid(input.Email), 400, "invalid_email", "Invalid email.");
        Check(owner || input.Role is "reader" or "custom", 400, "invalid_role", "Role must be reader or custom.");
        Check(input.Permissions is not null && input.Permissions.All(SaasPermissions.All.Contains) && input.StoreIds is not null && input.StoreIds.Length <= 100, 400, "invalid_permissions", "Invalid permissions or store scope.");
        var user = await users.FindByEmailAsync(input.Email);
        if (user is null)
        {
            user = new SaasUser { Id = Guid.NewGuid(), UserName = input.Email, Email = input.Email };
            IdentityCheck(await users.CreateAsync(user));
        }
        Check(!await db.Memberships.AnyAsync(x => x.TenantId == tenantId && x.UserId == user.Id), 409, "membership_exists", "User is already invited or a member.");
        db.Memberships.Add(new Membership { TenantId = tenantId, UserId = user.Id, Role = owner ? "owner" : input.Role, PermissionsJson = JsonSerializer.Serialize(input.Permissions), StoreIdsJson = JsonSerializer.Serialize(input.StoreIds), AllStores = owner || input.AllStores, IsActive = false });
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        db.Invitations.Add(new Invitation { TenantId = tenantId, UserId = user.Id, TokenHash = Hash(token), ExpiresAt = DateTimeOffset.UtcNow.AddDays(2) });
        db.AccountMails.Add(new AccountMail { Email = input.Email, Purpose = "invitation", ProtectedPayload = protection.CreateProtector("account-mail.v1").Protect(JsonSerializer.Serialize(new { tenantId, email = input.Email, token })) });
        Audit(db, http, tenantId, "user.invited", user.Id.ToString());
        await db.SaveChangesAsync();
        return new { userId = user.Id, email = input.Email, expiresInHours = 48, developmentToken = env.IsDevelopment() ? token : null };
    }
    public static IEndpointRouteBuilder MapSaasPlatformEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var platform = endpoints.MapGroup("/api/platform").RequireAuthorization("platform");
        platform.MapGet("/tenants", async (SaasDbContext db) => Data(await db.Tenants.AsNoTracking().OrderBy(x => x.Slug).Take(500).Select(x => new { x.Id, x.Slug, x.Name, x.IsActive, x.Plan, x.ConnectionName, x.ConfigVersion }).ToListAsync()));
        platform.MapPost("/tenants", async (CreateTenantInput input, HttpContext http, SaasDbContext db, IConfiguration config, UserManager<SaasUser> users, IDataProtectionProvider protection, IHostEnvironment env) =>
        {
            Check(Regex.IsMatch(input.Slug ?? "", "^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$"), 400, "invalid_slug", "Use a lowercase DNS label.");
            Check(input.Name is { Length: > 0 and <= 150 }, 400, "invalid_name", "Tenant name is required.");
            var allowed = config.GetSection("Saas:AllowedConnections").Get<string[]>() ?? ["PizzaERP"];
            Check(allowed.Contains(input.ConnectionName) && !string.IsNullOrEmpty(config.GetConnectionString(input.ConnectionName)), 400, "invalid_placement", "Unknown business connection name.");
            var host = $"{input.Slug}.{config["Saas:TenantDomainSuffix"] ?? "localhost"}";
            Check(host != config["Saas:PlatformHost"], 409, "reserved_domain", "Reserved platform domain.");
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            Check(!await db.Tenants.AnyAsync(x => x.Slug == input.Slug) && !await db.Domains.AnyAsync(x => x.Host == host), 409, "tenant_exists", "Tenant already exists.");
            var tenant = new Tenant { Slug = input.Slug!, Name = input.Name, ConnectionName = input.ConnectionName };
            db.Tenants.Add(tenant); db.Domains.Add(new TenantDomain { Host = host, TenantId = tenant.Id });
            await db.SaveChangesAsync();
            var invitation = await InviteAsync(new InviteInput(input.OwnerEmail, "owner", [], true, []), tenant.Id, http, db, users, protection, env, true);
            Audit(db, http, tenant.Id, "tenant.created");
            await db.SaveChangesAsync(); await tx.CommitAsync();
            return Data(new { tenantId = tenant.Id, host, invitation }, 201);
        });
        platform.MapPut("/tenants/{id:guid}/subscription", async (Guid id, SubscriptionInput input, HttpContext http, SaasDbContext db) =>
        {
            Check(input.Plan is { Length: > 0 and <= 50 } && input.Features is not null && input.Features.All(x => x is "catalog" or "sample"), 400, "invalid_subscription", "Invalid plan or features.");
            var tenant = await db.Tenants.FindAsync(id) ?? throw new SaasApiException(404, "tenant_not_found", "Tenant not found.");
            tenant.IsActive = input.IsActive; tenant.Plan = input.Plan; tenant.FeaturesJson = JsonSerializer.Serialize(input.Features.Distinct()); tenant.ConfigVersion++;
            Audit(db, http, id, "subscription.updated"); await db.SaveChangesAsync(); return Data(new { tenant.Id, tenant.IsActive, tenant.Plan, features = input.Features });
        });
        platform.MapGet("/tenants/{id:guid}/configuration", async (Guid id, SaasDbContext db) => Data(Config(await db.Tenants.FindAsync(id) ?? throw new SaasApiException(404, "tenant_not_found", "Tenant not found."))));
        platform.MapPut("/tenants/{id:guid}/configuration", async (Guid id, ConfigInput input, HttpContext http, SaasDbContext db) =>
        {
            ValidateTheme(input);
            var tenant = await db.Tenants.FindAsync(id) ?? throw new SaasApiException(404, "tenant_not_found", "Tenant not found.");
            Check(tenant.ConfigVersion == input.Version, 409, "config_conflict", "Reload configuration before saving.");
            // Previous validated configuration is retained in audit for rollback.
            Audit(db, http, id, "configuration.updated", JsonSerializer.Serialize(Config(tenant)));
            tenant.ThemeJson = JsonSerializer.Serialize(input.Theme, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            tenant.RulesJson = JsonSerializer.Serialize(new { sampleUppercase = input.SampleUppercase }); tenant.ConfigVersion++;
            await db.SaveChangesAsync(); return Data(Config(tenant));
        });
        platform.MapGet("/tenants/{id:guid}/usage", async (Guid id, SaasDbContext db) => Data(new { tenantId = id, sampleJobs = await db.SampleJobs.CountAsync(x => x.TenantId == id), completedSampleJobs = await db.SampleJobs.CountAsync(x => x.TenantId == id && x.State == "Completed") }));
        platform.MapGet("/audit", async (SaasDbContext db, Guid? tenantId, long? before) => Data(await db.Audit.AsNoTracking().Where(x => (!tenantId.HasValue || x.TenantId == tenantId) && (!before.HasValue || x.Id < before)).OrderByDescending(x => x.Id).Take(100).ToListAsync()));
        var tenantApi = endpoints.MapGroup("/api/tenant");
        tenantApi.MapGet("/configuration", (ResolvedTenant resolved) =>
        {
            Check(resolved.Tenant is not null, 404, "tenant_required", "Open a tenant host.");
            return Data(Config(resolved.Tenant));
        }).RequireAuthorization();
        tenantApi.MapGet("/members", async (ResolvedTenant resolved, SaasDbContext db) => Data(await (from m in db.Memberships join u in db.Users on m.UserId equals u.Id where m.TenantId == resolved.Tenant!.Id select new { u.Id, u.Email, m.Role, m.IsActive, m.AllStores, m.StoreIdsJson, m.PermissionsJson }).Take(500).ToListAsync())).RequireAuthorization("tenant.users");
        tenantApi.MapPost("/invitations", async (InviteInput input, HttpContext http, ResolvedTenant resolved, SaasDbContext db, UserManager<SaasUser> users, IDataProtectionProvider protection, IHostEnvironment env, ISqlConnectionFactory sql) =>
        {
            var actor = await db.Memberships.SingleAsync(x => x.TenantId == resolved.Tenant!.Id && x.UserId == UserId(http));
            Check(actor.Role == "owner", 403, "owner_required", "Only the owner can assign access.");
            await ValidateStores(input.StoreIds, sql, http.RequestAborted);
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var result = await InviteAsync(input, resolved.Tenant!.Id, http, db, users, protection, env);
            await tx.CommitAsync(); return Data(result, 201);
        }).RequireAuthorization("tenant.users");
        tenantApi.MapPut("/members/{userId:guid}", async (Guid userId, MembershipInput input, HttpContext http, ResolvedTenant resolved, SaasDbContext db, ISqlConnectionFactory sql) =>
        {
            var tid = resolved.Tenant!.Id;
            var actor = await db.Memberships.SingleAsync(x => x.TenantId == tid && x.UserId == UserId(http));
            Check(actor.Role == "owner", 403, "owner_required", "Only the owner can assign access.");
            var member = await db.Memberships.FindAsync(tid, userId) ?? throw new SaasApiException(404, "member_not_found", "Member not found.");
            Check(member.Role != "owner" && input.Role is "reader" or "custom" && input.Permissions is not null && input.Permissions.All(SaasPermissions.All.Contains), 400, "invalid_membership", "Owner cannot be changed here; validate role and permissions.");
            await ValidateStores(input.StoreIds, sql, http.RequestAborted);
            member.IsActive = input.IsActive; member.Role = input.Role; member.PermissionsJson = JsonSerializer.Serialize(input.Permissions); member.AllStores = input.AllStores; member.StoreIdsJson = JsonSerializer.Serialize(input.StoreIds);
            Audit(db, http, tid, "membership.updated", userId.ToString()); await db.SaveChangesAsync(); return Data(new { updated = true });
        }).RequireAuthorization("tenant.users");
        tenantApi.MapGet("/stores", async (HttpContext http, ResolvedTenant resolved, SaasDbContext db, ISqlConnectionFactory sql) =>
        {
            var oidc = http.User.Identity?.AuthenticationType == "Bearer";
            var member = oidc ? null : await db.Memberships.SingleAsync(x => x.TenantId == resolved.Tenant!.Id && x.UserId == UserId(http));
            var allowed = oidc ? http.User.FindAll("store").Select(c => int.Parse(c.Value)).ToArray() : JsonSerializer.Deserialize<int[]>(member!.StoreIdsJson) ?? [];
            var allStores = oidc ? http.User.HasClaim("all_stores", "true") : member!.AllStores;
            await using var connection = await sql.OpenConnectionAsync(http.RequestAborted);
            await using var command = connection.CreateCommand(); command.CommandText = "SELECT StoreId, StoreCode, StoreName FROM Auth.Stores WHERE IsActive=1";
            await using var reader = await command.ExecuteReaderAsync(http.RequestAborted);
            var result = new List<object>();
            while (await reader.ReadAsync(http.RequestAborted)) if (allStores || allowed.Contains(reader.GetInt32(0))) result.Add(new { storeId = reader.GetInt32(0), storeCode = reader.GetString(1), storeName = reader.GetString(2) });
            return Data(result);
        }).RequireAuthorization("catalog.read");
        tenantApi.MapPost("/stores", async (StoreInput input, HttpContext http, ISqlConnectionFactory sql, ResolvedTenant resolved, SaasDbContext db) =>
        {
            Check(http.RequestServices.GetRequiredService<IConfiguration>().GetValue("Store:WriterEnabled", true), 409, "store_writer_disabled", "Legacy Store writer is disabled for extraction.");
            Check(input.StoreCode is { Length: > 0 and <= 20 } && input.StoreName is { Length: > 0 and <= 150 } && input.Address is { Length: > 0 and <= 255 } && (input.Phone is null || input.Phone.Length <= 20), 400, "invalid_store", "Invalid store fields.");
            await using var c = await sql.OpenConnectionAsync(http.RequestAborted); await using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT Auth.Stores(StoreCode,StoreName,Address,Phone) OUTPUT INSERTED.StoreId VALUES(@Code,@Name,@Address,@Phone)";
            foreach (var item in new (string Name, object? Value)[] { ("@Code", input.StoreCode), ("@Name", input.StoreName), ("@Address", input.Address), ("@Phone", input.Phone) })
            { var p = cmd.CreateParameter(); p.ParameterName = item.Name; p.Value = item.Value ?? DBNull.Value; cmd.Parameters.Add(p); }
            var id = Convert.ToInt32(await cmd.ExecuteScalarAsync(http.RequestAborted));
            Audit(db, http, resolved.Tenant!.Id, "store.created", id.ToString()); await db.SaveChangesAsync();
            return Data(new { storeId = id, input.StoreCode, input.StoreName, input.Address, input.Phone }, 201);
        }).RequireAuthorization("tenant.stores");
        return endpoints;
    }
    private static async Task ValidateStores(int[] ids, ISqlConnectionFactory sql, CancellationToken token)
    {
        Check(ids is not null && ids.Length <= 100 && ids.All(x => x > 0), 400, "invalid_stores", "Invalid store scope.");
        if (ids.Length == 0) return;
        await using var connection = await sql.OpenConnectionAsync(token);
        await using var command = connection.CreateCommand(); command.CommandText = "SELECT StoreId FROM Auth.Stores WHERE IsActive=1";
        await using var reader = await command.ExecuteReaderAsync(token);
        var known = new HashSet<int>(); while (await reader.ReadAsync(token)) known.Add(reader.GetInt32(0));
        Check(ids.All(known.Contains), 400, "invalid_stores", "Store does not belong to this tenant.");
    }
}
