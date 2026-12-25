using PizzaERP.Infrastructure.Shared;
using PizzaERP.Modules.Catalog.Infrastructure;
using PizzaERP.Modules.Identity.Infrastructure;
using PizzaERP.Modules.Inventory.Infrastructure;
using PizzaERP.Modules.Sales.Infrastructure;
using PizzaERP.Modules.Identity.Infrastructure.Saas;
using PizzaERP.Web.ApiService.Saas;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);
if (!builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Saas:AllowHttpDevelopment"))
    throw new InvalidOperationException("HTTP authentication is allowed only in Development.");
var keyPath = builder.Configuration["Saas:DataProtectionKeysPath"];
if (!builder.Environment.IsDevelopment() && string.IsNullOrWhiteSpace(keyPath))
    throw new InvalidOperationException("Persist Data Protection keys using Saas:DataProtectionKeysPath before production startup.");
var protection = builder.Services.AddDataProtection().SetApplicationName("PizzaERP.Saas.v1");
if (!string.IsNullOrWhiteSpace(keyPath)) protection.PersistKeysToFileSystem(new DirectoryInfo(keyPath));
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.OnRejected = (ctx, _) => { ctx.HttpContext.Response.Headers.RetryAfter = "60"; return ValueTask.CompletedTask; };
    o.GlobalLimiter = PartitionedRateLimiter.CreateChained(PartitionedRateLimiter.Create<HttpContext, string>(http => RateLimitPartition.GetFixedWindowLimiter(
        http.User.FindFirst("sid")?.Value ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })),
        PartitionedRateLimiter.Create<HttpContext, string>(http => RateLimitPartition.GetFixedWindowLimiter(
            http.RequestServices.GetRequiredService<ResolvedTenant>().Tenant?.Id.ToString() ?? "platform",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 1000, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })));
    o.AddPolicy("auth", http => RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = builder.Configuration.GetValue("Saas:AuthRequestsPerMinute", 30), Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 1024 * 1024);
builder.Services.AddSingleton<PreTenantBudget>();

builder.Services.AddProblemDetails();
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddPizzaErpSqlServer();
builder.Services.AddIdentityModule(builder.Configuration);
builder.Services.AddLegacyTokens(builder.Configuration, builder.Environment);
builder.Services.AddCatalogModule(builder.Configuration);
builder.Services.AddSalesModule(builder.Configuration);
builder.Services.AddInventoryModule(builder.Configuration);
builder.Services.AddCors(options => options.AddPolicy("ConfiguredOrigins", policy =>
{
    var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
    if (allowedOrigins.Length > 0)
    {
        policy.WithOrigins(allowedOrigins).AllowCredentials().AllowAnyHeader().AllowAnyMethod().WithExposedHeaders("ETag", "Location");
    }
}));

var app = builder.Build();
if (await SaasBootstrap.RunAsync(app.Services, app.Configuration, args)) return;

app.UseExceptionHandler();
app.UseStatusCodePages(async statusContext =>
{
    var context = statusContext.HttpContext;
    var code = ApiNotifications.FromStatus(context.Response.StatusCode);
    var problem = ApiNotifications.Problem(code, context);
    problem.Status = context.Response.StatusCode;
    await context.Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json", cancellationToken: context.RequestAborted);
});
app.UseCors("ConfiguredOrigins");
app.Use(async (http, next) =>
{
    using var lease = await http.RequestServices.GetRequiredService<PreTenantBudget>().Limiter.AcquireAsync(http, cancellationToken: http.RequestAborted);
    if (!lease.IsAcquired) { http.Response.Headers.RetryAfter = "60"; await Results.Problem(statusCode: 429, title: "rate_limited").ExecuteAsync(http); return; }
    await next(http);
});
app.Use(async (http, next) =>
{
    if (!string.IsNullOrEmpty(app.Configuration["Authentication:Authority"]) && http.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
    {
        var result = await http.AuthenticateAsync("Bearer");
        if (!result.Succeeded) { http.Response.StatusCode = 401; return; }
        http.User = result.Principal!; await next(http); return;
    }
    await new TenantResolutionMiddleware(_ => next(http)).InvokeAsync(http, http.RequestServices.GetRequiredService<SaasDbContext>(),
        http.RequestServices.GetRequiredService<ResolvedTenant>(), http.RequestServices.GetRequiredService<TenantContext>(), app.Configuration);
});
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
app.Use(async (http, next) =>
{
    if (!app.Configuration.GetValue("Catalog:WriterEnabled", true) && http.Request.Path.StartsWithSegments("/api/catalog") && http.Request.Method is not ("GET" or "HEAD" or "OPTIONS"))
    { await Results.Problem(statusCode: 409, title: "catalog_writer_disabled").ExecuteAsync(http); return; }
    await next(http);
});
app.Use(async (http, next) =>
{
    http.Response.Headers.CacheControl = "no-store";
    if (http.Request.Path.StartsWithSegments("/api") && http.Request.Method is not ("GET" or "HEAD" or "OPTIONS") && http.User.Identity?.AuthenticationType != "Bearer")
    {
        try { await http.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(http); }
        catch (AntiforgeryValidationException) { await Results.Problem(statusCode: 400, title: "csrf_invalid", detail: "Fetch /api/auth/csrf and send X-CSRF-TOKEN.").ExecuteAsync(http); return; }
    }
    await next(http);
});
app.MapGet("/", () => Results.Ok(new { service = "PizzaERP API", status = "ready" }));
app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));
app.MapGet("/health/ready", async (SaasDbContext db, CancellationToken token) =>
{
    try { await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.CountAsync(db.Tenants, token); return Results.Ok(new { status = "ready" }); }
    catch { return Results.StatusCode(503); }
});
app.MapCatalogProductEndpoints();
app.MapCatalogManagementEndpoints();
app.MapSaasAuthEndpoints();
app.MapSaasPlatformEndpoints();
app.MapSampleJobEndpoints();

app.Run();

public partial class Program;

public sealed class PreTenantBudget : IDisposable
{
    public PartitionedRateLimiter<HttpContext> Limiter { get; } = PartitionedRateLimiter.Create<HttpContext, string>(http =>
        RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ =>
            new FixedWindowRateLimiterOptions { PermitLimit = 300, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    public void Dispose() => Limiter.Dispose();
}
