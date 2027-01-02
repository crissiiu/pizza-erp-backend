using System.Security.Cryptography.X509Certificates;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using PizzaERP.Identity.Api;
using PizzaERP.Identity.Api.Saas;
using PizzaERP.Identity.Infrastructure;
using PizzaERP.Identity.Infrastructure.Saas;
using PizzaERP.Infrastructure.Shared;
using PizzaERP.Observability;
using static OpenIddict.Abstractions.OpenIddictConstants;

var builder = WebApplication.CreateBuilder(args);
builder.AddPizzaTelemetry("pizza-identity");
if (!builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Saas:AllowHttpDevelopment"))
    throw new InvalidOperationException("HTTP authentication is development-only.");
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 1048576);
var keys = builder.Services.AddDataProtection().SetApplicationName("PizzaERP.Identity.v1");
var keyPath = builder.Configuration["Saas:DataProtectionKeysPath"];
if (!string.IsNullOrEmpty(keyPath)) keys.PersistKeysToFileSystem(new DirectoryInfo(keyPath));
else if (!builder.Environment.IsDevelopment()) throw new InvalidOperationException("Persist Identity Data Protection keys.");
builder.Services.AddScoped<TenantContext>();
builder.Services.AddIdentityModule(builder.Configuration);
builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient<LegacyStoreDirectory>(client =>
{
    var mode = builder.Configuration["Store:DirectoryMode"] ?? "legacy";
    if (mode is not ("legacy" or "extracted")) throw new InvalidOperationException("Store:DirectoryMode must be legacy or extracted.");
    client.BaseAddress = new Uri(mode == "extracted"
        ? builder.Configuration["Store:Api"] ?? throw new InvalidOperationException("Set Store:Api for extracted directory.")
        : builder.Configuration["Legacy:StoreApi"] ?? "http://localhost:5383/");
    client.Timeout = TimeSpan.FromSeconds(5);
});
builder.Services.AddProblemDetails();
var knownProxies = builder.Configuration.GetSection("Proxy:KnownProxies").Get<string[]>() ?? [];
if (knownProxies.Length > 0) builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
    o.ForwardLimit = 1;
    o.KnownNetworks.Clear(); o.KnownProxies.Clear();
    foreach (var ip in knownProxies) o.KnownProxies.Add(System.Net.IPAddress.Parse(ip));
    foreach (var host in (builder.Configuration["AllowedHosts"] ?? "localhost").Split(';')) o.AllowedHosts.Add(host);
});
builder.Services.AddExceptionHandler<IdentityExceptionHandler>();
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.AddPolicy("auth", http => RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});
builder.Services.AddOpenIddict()
    .AddCore(o => o.UseEntityFrameworkCore().UseDbContext<SaasDbContext>())
    .AddServer(o =>
    {
        o.SetIssuer(new Uri(builder.Configuration["Oidc:Issuer"] ?? throw new InvalidOperationException("Configure Oidc:Issuer.")));
        o.SetAuthorizationEndpointUris("/connect/authorize").SetTokenEndpointUris("/connect/token")
            .SetUserInfoEndpointUris("/connect/userinfo").SetRevocationEndpointUris("/connect/revoke")
            .SetEndSessionEndpointUris("/connect/logout");
        o.AllowAuthorizationCodeFlow().AllowRefreshTokenFlow().RequireProofKeyForCodeExchange();
        o.RegisterScopes(Scopes.OpenId, Scopes.Profile, Scopes.Email, Scopes.OfflineAccess, "catalog", "identity", "store", "inventory", "ordering", "payment", "kitchen", "customer", "promotion", "notification", "reporting");
        o.SetAccessTokenLifetime(TimeSpan.FromMinutes(5));
        o.SetRefreshTokenLifetime(TimeSpan.FromHours(8));
        o.DisableAccessTokenEncryption();
        if (builder.Environment.IsDevelopment()) o.AddDevelopmentEncryptionCertificate().AddDevelopmentSigningCertificate();
        else
        {
            o.AddEncryptionCertificate(new X509Certificate2(builder.Configuration["Oidc:EncryptionCertificate"] ?? throw new InvalidOperationException("Configure encryption certificate."), builder.Configuration["Oidc:EncryptionPassword"]));
            o.AddSigningCertificate(new X509Certificate2(builder.Configuration["Oidc:SigningCertificate"] ?? throw new InvalidOperationException("Configure signing certificate."), builder.Configuration["Oidc:SigningPassword"]));
            foreach (var path in builder.Configuration.GetSection("Oidc:PreviousSigningCertificates").Get<string[]>() ?? [])
                o.AddSigningCertificate(new X509Certificate2(path, builder.Configuration["Oidc:PreviousSigningPassword"]));
        }
        var host = o.UseAspNetCore().EnableAuthorizationEndpointPassthrough().EnableTokenEndpointPassthrough()
            .EnableUserInfoEndpointPassthrough().EnableEndSessionEndpointPassthrough();
        if (builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Saas:AllowHttpDevelopment")) host.DisableTransportSecurityRequirement();
    })
    .AddValidation(o => { o.UseLocalServer(); o.AddAudiences("pizza-identity"); o.UseAspNetCore(); });
builder.Services.AddOptions<OpenIddict.Server.OpenIddictServerOptions>().Configure<IConfiguration, IHostEnvironment>((options, config, environment) =>
{
    var issuer = new Uri(config["Oidc:Issuer"] ?? throw new InvalidOperationException("Configure Oidc:Issuer."));
    if (issuer.Scheme != "https" && !environment.IsDevelopment()) throw new InvalidOperationException("Production OIDC issuer must use HTTPS.");
    options.Issuer = issuer;
});
builder.Services.AddOptions<OpenIddict.Server.AspNetCore.OpenIddictServerAspNetCoreOptions>()
    .Configure<IConfiguration, IHostEnvironment>((options, config, environment) =>
        options.DisableTransportSecurityRequirement = environment.IsDevelopment() && config.GetValue<bool>("Saas:AllowHttpDevelopment"));
builder.Services.AddAuthentication(o => { o.DefaultScheme = "identity"; o.DefaultChallengeScheme = "identity"; })
    .AddPolicyScheme("identity", null, o => o.ForwardDefaultSelector = c =>
        c.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? OpenIddict.Validation.AspNetCore.OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme : "Saas");

var app = builder.Build();
if (args.Contains("--initialize-identity"))
{
    using var scope = app.Services.CreateScope();
    var info = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(app.Configuration.GetConnectionString("SaasControl"));
    if (info.InitialCatalog != app.Configuration["Identity:ExpectedDatabase"] || info.InitialCatalog is "master" or "model" or "msdb" or "tempdb" or "PizzaERP_DB")
        throw new InvalidOperationException("Explicit new Identity database is required; configure Identity:ExpectedDatabase.");
    await scope.ServiceProvider.GetRequiredService<SaasDbContext>().Database.EnsureCreatedAsync();
    await OidcBootstrap.RegisterClientAsync(scope.ServiceProvider, app.Configuration);
    return;
}
if (args.Contains("--register-oidc-client"))
{
    using var scope = app.Services.CreateScope();
    await OidcBootstrap.RegisterClientAsync(scope.ServiceProvider, app.Configuration);
    return;
}
if (await SaasBootstrap.RunAsync(app.Services, app.Configuration, args)) return;
app.UseExceptionHandler();
if (knownProxies.Length > 0) app.UseForwardedHeaders();
app.Use(async (http, next) =>
{
    http.Response.Headers.CacheControl = "no-store";
    http.Response.Headers["X-Frame-Options"] = "DENY";
    http.Response.Headers["Referrer-Policy"] = "no-referrer";
    if (http.Request.Path.StartsWithSegments("/api"))
    {
        await new TenantResolutionMiddleware(_ => next(http)).InvokeAsync(http,
            http.RequestServices.GetRequiredService<SaasDbContext>(), http.RequestServices.GetRequiredService<ResolvedTenant>(),
            http.RequestServices.GetRequiredService<TenantContext>(), app.Configuration);
        return;
    }
    // The OIDC issuer has a canonical host. A tenant is selected only from the registry,
    // then tied to membership and the registered callback at the authorization endpoint.
    if (Guid.TryParse(http.Request.Query["tenant"], out var tenantId))
    {
        var db = http.RequestServices.GetRequiredService<SaasDbContext>();
        http.RequestServices.GetRequiredService<ResolvedTenant>().Tenant = await db.Tenants.AsNoTracking()
            .SingleOrDefaultAsync(t => t.Id == tenantId && t.IsActive, http.RequestAborted);
    }
    else if (http.Request.Query["tenant"] == "platform") http.RequestServices.GetRequiredService<ResolvedTenant>().IsPlatform = true;
    await next(http);
});
app.UseAuthentication();
app.UseRateLimiter();
app.Use(async (http, next) =>
{
    if (http.Request.Path.StartsWithSegments("/api") && http.User.Identity?.IsAuthenticated == true && http.Request.Headers.ContainsKey("Authorization"))
    {
        if (!http.User.FindAll("scope").SelectMany(c => c.Value.Split(' ')).Contains("identity")) { http.Response.StatusCode = 403; return; }
        if (!await OidcEndpoints.IsCurrentAsync(http.User, http.RequestServices.GetRequiredService<SaasDbContext>(), http.RequestAborted))
        { http.Response.StatusCode = 401; return; }
        var resolved = http.RequestServices.GetRequiredService<ResolvedTenant>();
        if (http.User.FindFirst("tenant")?.Value != resolved.Tenant?.Id.ToString()) { http.Response.StatusCode = 403; return; }
    }
    await next(http);
});
app.UseAuthorization();
app.Use(async (http, next) =>
{
    if (http.Request.Path.StartsWithSegments("/api") && http.Request.Method is not ("GET" or "HEAD" or "OPTIONS") && !http.Request.Headers.ContainsKey("Authorization"))
    {
        try { await http.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(http); }
        catch (AntiforgeryValidationException) { await Results.Problem(statusCode: 400, title: "csrf_invalid").ExecuteAsync(http); return; }
    }
    await next(http);
});
app.MapGet("/health/live", () => Results.Ok(new { service = "identity" }));
app.MapGet("/health/ready", async (SaasDbContext db, CancellationToken token) =>
{
    try { await db.Tenants.CountAsync(token); return Results.Ok(); } catch { return Results.StatusCode(503); }
});
app.MapSaasAuthEndpoints();
app.MapSaasPlatformEndpoints();
app.MapIdentityProtocol();
app.Run();
public partial class Program;
