using System.Security.Claims;
using System.Collections.Immutable;
using Microsoft.AspNetCore;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using PizzaERP.Identity.Infrastructure.Saas;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace PizzaERP.Identity.Api;

public static class OidcEndpoints
{
    private const string Scheme = OpenIddictServerAspNetCoreDefaults.AuthenticationScheme;

    public static bool LocalReturnUrl(string? value) => value is not null && value.StartsWith("/connect/authorize?", StringComparison.Ordinal)
        && !value.Contains('\\') && !value.Contains('\r') && !value.Contains('\n');

    public static void MapIdentityProtocol(this WebApplication app)
    {
        app.MapGet("/account/login", (HttpContext http, IAntiforgery csrf) =>
        {
            if (!LocalReturnUrl(http.Request.Query["returnUrl"])) return Results.BadRequest();
            var encode = HtmlEncoder.Default;
            var token = encode.Encode(csrf.GetAndStoreTokens(http).RequestToken!);
            var ret = encode.Encode(http.Request.Query["returnUrl"].ToString());
            var error = http.Request.Query.ContainsKey("error") ? "<p role=\"alert\">Đăng nhập thất bại. Kiểm tra mật khẩu và mã MFA.</p>" : "";
            return Results.Content($"""
                <!doctype html><html lang="vi"><meta charset="utf-8"><meta name="viewport" content="width=device-width">
                <title>Đăng nhập PizzaERP</title><main style="max-width:420px;margin:10vh auto;font-family:system-ui">
                <h1>PizzaERP</h1>{error}<form method="post">
                <input type="hidden" name="__RequestVerificationToken" value="{token}">
                <input type="hidden" name="returnUrl" value="{ret}">
                <p><label>Email <input type="email" name="email" required autocomplete="username"></label></p>
                <p><label>Mật khẩu <input type="password" name="password" required autocomplete="current-password"></label></p>
                <p><label>Mã MFA <input name="totpCode" autocomplete="one-time-code"></label></p>
                <p><label>Mã khôi phục <input name="recoveryCode" autocomplete="off"></label></p>
                <button>Đăng nhập</button></form></main></html>
                """, "text/html; charset=utf-8");
        }).RequireRateLimiting("auth");

        app.MapPost("/account/login", async (HttpContext http, IAntiforgery csrf, UserManager<SaasUser> users, SaasDbContext db,
            ResolvedTenant resolved, SessionService sessions) =>
        {
            try { await csrf.ValidateRequestAsync(http); } catch (AntiforgeryValidationException) { return Results.BadRequest(); }
            var form = await http.Request.ReadFormAsync();
            var ret = form["returnUrl"].ToString();
            if (!LocalReturnUrl(ret)) return Results.BadRequest();
            var user = await users.FindByEmailAsync(form["email"].ToString());
            var permitted = user is { IsActive: true, EmailConfirmed: true } && !await users.IsLockedOutAsync(user)
                && (resolved.IsPlatform ? user.IsPlatformAdmin : resolved.Tenant is { } tenant && await db.Memberships.AnyAsync(m => m.UserId == user.Id && m.TenantId == tenant.Id && m.IsActive));
            var password = form["password"].ToString();
            var valid = permitted && password.Length is > 0 and <= 1024 && await users.CheckPasswordAsync(user!, password);
            var mfa = false;
            if (valid && user!.TwoFactorEnabled)
            {
                mfa = await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, form["totpCode"].ToString().Replace(" ", ""));
                if (!mfa && !string.IsNullOrEmpty(form["recoveryCode"])) mfa = (await users.RedeemTwoFactorRecoveryCodeAsync(user, form["recoveryCode"]!)).Succeeded;
                valid = mfa;
            }
            if (!valid)
            {
                if (user is not null && permitted) await users.AccessFailedAsync(user);
                return Results.Redirect($"/account/login?tenant={Uri.EscapeDataString(http.Request.Query["tenant"]!)}&returnUrl={Uri.EscapeDataString(ret)}&error=1");
            }
            await users.ResetAccessFailedCountAsync(user!);
            await sessions.SignInAsync(http, user!, resolved.Tenant?.Id, mfa);
            return Results.Redirect(ret);
        }).DisableAntiforgery().RequireRateLimiting("auth");

        app.MapGet("/connect/authorize", async (HttpContext http, SaasDbContext db, ResolvedTenant resolved) =>
        {
            var request = http.GetOpenIddictServerRequest() ?? throw new InvalidOperationException();
            // Registering a URI is insufficient: tenant A must never receive tenant B's code.
            var callback = new Uri(request.RedirectUri!);
            var callbackHost = callback.Host.ToLowerInvariant();
            var validCallback = resolved.Tenant is { } tenant
                ? await db.Domains.AnyAsync(d => d.TenantId == tenant.Id && d.Host == callbackHost)
                : resolved.IsPlatform && callbackHost == app.Configuration["Saas:PlatformHost"];
            if (!validCallback) return Deny(Errors.InvalidRequest, "Tenant does not own the callback host.");
            var cookie = await http.AuthenticateAsync("Saas");
            if (!cookie.Succeeded)
            {
                var ret = http.Request.Path + http.Request.QueryString;
                return Results.Redirect($"/account/login?tenant={Uri.EscapeDataString(http.Request.Query["tenant"]!)}&returnUrl={Uri.EscapeDataString(ret)}");
            }
            if (!await IsCurrentAsync(cookie.Principal!, db, http.RequestAborted)) return Deny(Errors.AccessDenied, "Session is no longer active.");
            if (resolved.IsPlatform && !cookie.Principal!.HasClaim("mfa", "true")) return Deny(Errors.AccessDenied, "Enroll platform MFA using the legacy account page before OIDC cutover.");
            return await IssueAsync(cookie.Principal!, request.GetScopes(), db, http.RequestAborted);
        });

        app.MapPost("/connect/token", async (HttpContext http, SaasDbContext db) =>
        {
            var request = http.GetOpenIddictServerRequest() ?? throw new InvalidOperationException();
            if (!request.IsAuthorizationCodeGrantType() && !request.IsRefreshTokenGrantType()) return Deny(Errors.UnsupportedGrantType, "Unsupported grant.");
            var result = await http.AuthenticateAsync(Scheme);
            if (!result.Succeeded || !await IsCurrentAsync(result.Principal!, db, http.RequestAborted)) return Deny(Errors.InvalidGrant, "Session, user or membership is no longer active.");
            var scopes = result.Principal!.GetScopes();
            if (!string.IsNullOrEmpty(request.Scope)) scopes = scopes.Intersect(request.GetScopes()).ToImmutableArray();
            return await IssueAsync(result.Principal!, scopes, db, http.RequestAborted);
        }).DisableAntiforgery();

        app.MapGet("/connect/userinfo", async (HttpContext http, SaasDbContext db) =>
        {
            var auth = await http.AuthenticateAsync(OpenIddict.Validation.AspNetCore.OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
            if (!auth.Succeeded || !await IsCurrentAsync(auth.Principal!, db, http.RequestAborted)) return Results.Unauthorized();
            return Results.Json(new { sub = auth.Principal!.GetClaim(Claims.Subject), email = auth.Principal.FindFirstValue(ClaimTypes.Name), tenant = auth.Principal.FindFirstValue("tenant") });
        });
        app.MapMethods("/connect/logout", ["GET", "POST"], async (HttpContext http, SaasDbContext db, IAntiforgery csrf) =>
        {
            if (http.Request.Method == "GET") return Results.Content($"<form method=\"post\"><input type=\"hidden\" name=\"__RequestVerificationToken\" value=\"{HtmlEncoder.Default.Encode(csrf.GetAndStoreTokens(http).RequestToken!)}\"><button>Đăng xuất</button></form>", "text/html; charset=utf-8");
            try { await csrf.ValidateRequestAsync(http); } catch (AntiforgeryValidationException) { return Results.BadRequest(); }
            // OpenIddict validates the id_token_hint and registered post-logout URI first.
            var cookie = await http.AuthenticateAsync("Saas");
            if (Guid.TryParse(cookie.Principal?.FindFirstValue("sid"), out var id))
                await db.Sessions.Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true));
            await http.SignOutAsync("Saas");
            return Results.SignOut(authenticationSchemes: [Scheme]);
        });
    }

    public static async Task<bool> IsCurrentAsync(ClaimsPrincipal principal, SaasDbContext db, CancellationToken token)
    {
        if (!Guid.TryParse(principal.FindFirstValue("sid"), out var sid)) return false;
        var session = await db.Sessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sid, token);
        if (session is null || session.Revoked || session.ExpiresAt <= DateTimeOffset.UtcNow) return false;
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == session.UserId, token);
        if (user is null || !user.IsActive || user.SecurityStamp != session.SecurityStamp || user.LockoutEnd > DateTimeOffset.UtcNow || (user.TwoFactorEnabled && !session.MfaVerified)) return false;
        if (session.TenantId is not Guid tenant) return user.IsPlatformAdmin && session.MfaVerified;
        return await db.Tenants.AnyAsync(t => t.Id == tenant && t.IsActive, token)
            && await db.Memberships.AnyAsync(m => m.TenantId == tenant && m.UserId == user.Id && m.IsActive, token);
    }

    private static async Task<IResult> IssueAsync(ClaimsPrincipal source, IEnumerable<string> scopes, SaasDbContext db, CancellationToken token)
    {
        var sid = Guid.Parse(source.FindFirstValue("sid")!);
        var session = await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == sid, token);
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == session.UserId, token);
        var identity = new ClaimsIdentity(Scheme, Claims.Name, Claims.Role);
        identity.AddClaim(new Claim(Claims.Subject, user.Id.ToString()));
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()));
        identity.AddClaim(new Claim(ClaimTypes.Name, user.Email!));
        identity.AddClaim(new Claim(Claims.Email, user.Email!));
        identity.AddClaim(new Claim("email_verified", user.EmailConfirmed ? "true" : "false", ClaimValueTypes.Boolean));
        identity.AddClaim(new Claim("sid", session.Id.ToString()));
        identity.AddClaim(new Claim("mfa", session.MfaVerified ? "true" : "false"));
        if (session.TenantId is Guid tid)
        {
            var tenant = await db.Tenants.AsNoTracking().SingleAsync(t => t.Id == tid, token);
            var member = await db.Memberships.AsNoTracking().SingleAsync(m => m.TenantId == tid && m.UserId == user.Id, token);
            identity.AddClaim(new Claim("tenant", tid.ToString()));
            identity.AddClaim(new Claim("tenant_slug", tenant.Slug));
            identity.AddClaim(new Claim("tenant_name", tenant.Name));
            foreach (var feature in SaasPermissions.Features(tenant)) identity.AddClaim(new Claim("feature", feature));
            using (var rules = System.Text.Json.JsonDocument.Parse(tenant.RulesJson))
                identity.AddClaim(new Claim("sample_uppercase", rules.RootElement.TryGetProperty("sampleUppercase", out var rule) && rule.GetBoolean() ? "true" : "false"));
            identity.AddClaim(new Claim("all_stores", member.AllStores ? "true" : "false"));
            foreach (var id in System.Text.Json.JsonSerializer.Deserialize<int[]>(member.StoreIdsJson) ?? []) identity.AddClaim(new Claim("store", id.ToString()));
            foreach (var host in await db.Domains.Where(d => d.TenantId == tid).Select(d => d.Host).ToListAsync(token)) identity.AddClaim(new Claim("tenant_host", host));
            foreach (var permission in SaasPermissions.For(member).Where(p => (!p.StartsWith("catalog.") || SaasPermissions.Features(tenant).Contains("catalog")) && (!p.StartsWith("sample.") || SaasPermissions.Features(tenant).Contains("sample"))))
                identity.AddClaim(new Claim("permission", permission));
        }
        else identity.AddClaim(new Claim("platform", "true"));
        var principal = new ClaimsPrincipal(identity);
        var granted = scopes.ToArray();
        principal.SetScopes(granted);
        var resources = new List<string>();
        if (granted.Contains(Scopes.OpenId) || granted.Contains("identity")) resources.Add("pizza-identity");
        if (session.TenantId.HasValue && granted.Contains("identity")) resources.Add("pizza-legacy");
        if (session.TenantId.HasValue && granted.Contains("catalog")) resources.Add("pizza-catalog");
        if (session.TenantId.HasValue && granted.Contains("store")) resources.Add("pizza-store");
        if (session.TenantId.HasValue && granted.Contains("inventory")) resources.Add("pizza-inventory");
        if (session.TenantId.HasValue && granted.Contains("ordering")) resources.Add("pizza-ordering");
        if (session.TenantId.HasValue && granted.Contains("payment")) resources.Add("pizza-payment");
        if (session.TenantId.HasValue && granted.Contains("kitchen")) resources.Add("pizza-kitchen");
        if (session.TenantId.HasValue && granted.Contains("customer")) resources.Add("pizza-customer");
        if (session.TenantId.HasValue && granted.Contains("promotion")) resources.Add("pizza-promotion");
        if (session.TenantId.HasValue && granted.Contains("notification")) resources.Add("pizza-notification");
        if (session.TenantId.HasValue && granted.Contains("reporting")) resources.Add("pizza-reporting");
        principal.SetResources(resources);
        foreach (var claim in identity.Claims) claim.SetDestinations(Destinations.AccessToken);
        return Results.SignIn(principal, authenticationScheme: Scheme);
    }

    private static IResult Deny(string error, string description) => Results.Forbid(new AuthenticationProperties(new Dictionary<string, string?>
    { [OpenIddictServerAspNetCoreConstants.Properties.Error] = error, [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = description }), [Scheme]);
}
