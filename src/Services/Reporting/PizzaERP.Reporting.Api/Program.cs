using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Data.SqlClient;
using PizzaERP.Observability;
using PizzaERP.Reporting.Application;
using PizzaERP.Reporting.Infrastructure;
var builder = WebApplication.CreateBuilder(args);
builder.AddPizzaTelemetry("pizza-reporting-api");
static string Connection(IConfiguration c) => c.GetConnectionString("Reporting") ?? throw new InvalidOperationException("Configure Reporting DB");
static string Expected(IConfiguration c) => c["Reporting:ExpectedDatabase"] ?? throw new InvalidOperationException("Set expected Reporting DB");
if (args.Contains("--initialize-reporting")) { await ReportingStore.InitializeAsync(Connection(builder.Configuration), Expected(builder.Configuration)); return; }
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 16384);
builder.Services.AddProblemDetails(); builder.Services.AddReportingCore();
builder.Services.AddHttpClient("sources", c => { c.Timeout = TimeSpan.FromSeconds(3); c.MaxResponseContentBufferSize = 2097152; }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
{
    o.Authority = builder.Configuration["Authentication:Authority"]; o.Audience = "pizza-reporting"; o.MapInboundClaims = false;
    o.RequireHttpsMetadata = !(builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Authentication:AllowHttpDevelopment"));
    o.TokenValidationParameters = new() { ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true, ClockSkew = TimeSpan.FromSeconds(15) };
    o.Events = new JwtBearerEvents { OnTokenValidated = ctx =>
    {
        var user = ctx.Principal!; if (!Guid.TryParse(user.FindFirstValue("tenant"), out var tenant) || tenant == Guid.Empty || !Guid.TryParse(user.FindFirstValue("sub"), out var actor) || actor == Guid.Empty || !user.HasClaim("tenant_host", ctx.Request.Host.Host.ToLowerInvariant().TrimEnd('.'))) ctx.Fail("Signed actor, tenant and host required"); return Task.CompletedTask;
    }};
});
builder.Services.AddAuthorization(o =>
{
    o.AddPolicy("reporting.status", p => p.RequireAuthenticatedUser().RequireAssertion(c =>
        c.User.FindAll("scope").SelectMany(v => v.Value.Split(' ')).Contains("reporting") && c.User.FindAll("permission").Any(v => v.Value is "reporting.read" or "reporting.rebuild")));
    foreach (var permission in new[] { "reporting.read", "reporting.rebuild" })
        o.AddPolicy(permission, p => p.RequireAuthenticatedUser().RequireClaim("permission", permission).RequireAssertion(c => c.User.FindAll("scope").SelectMany(v => v.Value.Split(' ')).Contains("reporting")));
});
var app = builder.Build(); ReportingStore.RequireDatabase(Connection(app.Configuration), Expected(app.Configuration));
app.UseExceptionHandler();
app.Use(async (h, next) =>
{
    h.Response.Headers.CacheControl = "no-store";
    try { await next(h); }
    catch (ReportingFault e) { await Results.Problem(statusCode: e.Status, title: e.Message).ExecuteAsync(h); }
    catch (Exception e) when (e is ArgumentException or FormatException) { await Results.Problem(statusCode: 400, title: "invalid_reporting_filter").ExecuteAsync(h); }
    catch (Exception e) when (e is InvalidDataException or JsonException or KeyNotFoundException) { await Results.Problem(statusCode: 409, title: "reporting_source_data_requires_reconciliation").ExecuteAsync(h); }
    catch (SqlException e) when (e.Number is 2601 or 2627 or 51000) { await Results.Problem(statusCode: 409, title: "reporting_projection_conflict").ExecuteAsync(h); }
    catch (Exception e) when (e is SqlException or HttpRequestException || e is TaskCanceledException && !h.RequestAborted.IsCancellationRequested) { await Results.Problem(statusCode: 503, title: "reporting_dependency_unavailable").ExecuteAsync(h); }
});
app.UseAuthentication(); app.UseAuthorization();
app.MapGet("/health/live", () => Results.Ok(new { service = "Reporting" }));
app.MapGet("/health/ready", async (CancellationToken token) =>
{
    try
    {
        if (!Uri.TryCreate(app.Configuration["Authentication:Authority"], UriKind.Absolute, out _)) return Results.StatusCode(503);
        await using var c = new SqlConnection(Connection(app.Configuration)); await c.OpenAsync(token);
        await using var cmd = new SqlCommand("IF NOT EXISTS(SELECT 1 FROM sys.databases WHERE database_id=DB_ID() AND snapshot_isolation_state=1) THROW 51000,'Reporting snapshot isolation missing',1; SELECT TOP(0) GenerationId FROM Reporting.Active; SELECT TOP(0) Fingerprint FROM Reporting.Facts; SELECT TOP(0) RequestedAt FROM Reporting.Sources; IF NOT EXISTS(SELECT 1 FROM Reporting.SchemaVersions WHERE Version=1) THROW 51000,'Reporting schema missing',1", c); await cmd.ExecuteNonQueryAsync(token); return Results.Ok();
    }
    catch { return Results.StatusCode(503); }
});
var api = app.MapGroup("/api/reports");
api.MapGet("/status", (ReportingSettings settings) => Results.Ok(new { settings.Enabled, settings.BusinessTimeZone })).RequireAuthorization("reporting.status");
api.MapGet("/stores", async (HttpContext h, ReportingStore store, CancellationToken token) => Results.Ok(new { data = await store.StoresAsync(Actor(h), token) })).RequireAuthorization("reporting.read");
api.MapGet("/daily", async (DateOnly from, DateOnly to, Guid? storeId, string? timeZone, int? page, HttpContext h, ReportingStore store, CancellationToken token) => Results.Ok(new { data = await store.QueryAsync(Actor(h), from, to, storeId, timeZone, page ?? 1, token) })).RequireAuthorization("reporting.read");
api.MapGet("/generations", async (HttpContext h, ReportingStore store, CancellationToken token) => Results.Ok(new { data = await store.GenerationsAsync(Actor(h), token) })).RequireAuthorization("reporting.rebuild");
api.MapPost("/store-scopes/sync", async (HttpContext h, ReportingStore store, ReportingSettings settings, IHttpClientFactory clients, CancellationToken token) =>
{
    if (!settings.Enabled) throw new ReportingFault(503, "reporting_disabled");
    var actor = Actor(h); if (!actor.AllStores) throw new ReportingFault(403, "tenant_wide_reporting_permission_required");
    var scopes = await ReportingSourceClient.StoreScopesAsync(clients.CreateClient("sources"), app.Configuration["Reporting:StoreAddress"] ?? "", h.Request.Headers.Authorization.ToString(), h.Request.Host.Value,
        app.Environment.IsDevelopment() && app.Configuration.GetValue<bool>("Reporting:AllowHttpDevelopment"), token);
    await store.ImportScopesAsync(actor, scopes, token); return Results.Ok(new { data = new { stores = scopes.Count } });
}).RequireAuthorization("reporting.rebuild");
api.MapPost("/generations", async (StartGeneration input, HttpContext h, ReportingStore store, CancellationToken token) => Results.Ok(new { data = await store.StartAsync(Actor(h), input, token) })).RequireAuthorization("reporting.rebuild");
api.MapGet("/generations/{id:guid}", async (Guid id, HttpContext h, ReportingStore store, CancellationToken token) => Results.Ok(new { data = await store.GenerationAsync(Actor(h), id, token) })).RequireAuthorization("reporting.rebuild");
api.MapPost("/generations/{id:guid}/sources/{source}/pull", async (Guid id, string source, HttpContext h, ReportingStore store, IHttpClientFactory clients, CancellationToken token) =>
{
    var actor = Actor(h); await store.CaptureRequestAsync(actor, id, source, token);
    var generation = await store.GenerationAsync(actor, id, token); var cursor = generation.Sources.Single(v => v.Source == source);
    if (cursor.Complete && cursor.HistoryVerified) return Results.Ok(new { data = generation });
    var page = await ReportingSourceClient.PullAsync(clients.CreateClient("sources"), app.Configuration[$"Reporting:Sources:{source}:Address"] ?? "", source, cursor, h.Request.Headers.Authorization.ToString(), h.Request.Host.Value,
        app.Environment.IsDevelopment() && app.Configuration.GetValue<bool>("Reporting:AllowHttpDevelopment"), token);
    return Results.Ok(new { data = await store.ImportAsync(actor, id, cursor.Next, page, token) });
}).RequireAuthorization("reporting.rebuild");
api.MapPost("/generations/{id:guid}/reconcile", async (Guid id, HttpContext h, ReportingStore store, CancellationToken token) => Results.Ok(new { data = await store.ReconcileAsync(Actor(h), id, token) })).RequireAuthorization("reporting.rebuild");
api.MapPost("/generations/{id:guid}/activate", async (Guid id, SwitchGeneration input, HttpContext h, ReportingStore store, CancellationToken token) => Results.Ok(new { data = await store.ActivateAsync(Actor(h), id, input, token) })).RequireAuthorization("reporting.rebuild");
api.MapPost("/generations/{id:guid}/abort", async (Guid id, HttpContext h, ReportingStore store, CancellationToken token) => { await store.AbortAsync(Actor(h), id, token); return Results.NoContent(); }).RequireAuthorization("reporting.rebuild");
app.Run();
static ReportingActor Actor(HttpContext h) => new(Guid.Parse(h.User.FindFirstValue("tenant")!), Guid.Parse(h.User.FindFirstValue("sub")!), h.User.HasClaim("all_stores", "true"), h.User.FindAll("store").Select(v => int.TryParse(v.Value, out var n) ? n : 0).Where(n => n > 0).ToHashSet());
public partial class Program;
