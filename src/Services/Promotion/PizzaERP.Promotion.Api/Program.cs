using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Data.SqlClient;
using OpenTelemetry.Metrics;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Observability;
using PizzaERP.Promotion.Application;
using PizzaERP.Promotion.Infrastructure;
var builder = WebApplication.CreateBuilder(args);
builder.AddPizzaTelemetry("pizza-promotion-api");
static string Connection(IConfiguration c) => c.GetConnectionString("Promotion") ?? throw new InvalidOperationException("Configure Promotion DB.");
static string Expected(IConfiguration c) => c["Promotion:ExpectedDatabase"] ?? throw new InvalidOperationException("Set Promotion:ExpectedDatabase.");
if (args.Contains("--initialize-promotion")) { await PromotionStore.InitializeAsync(Connection(builder.Configuration), Expected(builder.Configuration)); return; }
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 16384);
builder.Services.AddProblemDetails();
builder.Services.AddSingleton(sp => new MessageStore(Connection(sp.GetRequiredService<IConfiguration>())));
builder.Services.AddSingleton(sp => new PromotionSettings(sp.GetRequiredService<IConfiguration>().GetValue<bool>("Promotion:Enabled")));
builder.Services.AddSingleton<PromotionStore>();
builder.Services.AddOpenTelemetry().WithMetrics(m => m.AddMeter("PizzaERP.Promotion"));
builder.Services.AddHttpClient("snapshots", c => { c.Timeout = TimeSpan.FromSeconds(3); c.MaxResponseContentBufferSize = 1048576; })
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
{
    o.Authority = builder.Configuration["Authentication:Authority"]; o.Audience = "pizza-promotion"; o.MapInboundClaims = false;
    o.RequireHttpsMetadata = !(builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Authentication:AllowHttpDevelopment"));
    o.TokenValidationParameters = new() { ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true, ClockSkew = TimeSpan.FromSeconds(15) };
    o.Events = new JwtBearerEvents { OnTokenValidated = ctx =>
    {
        var user = ctx.Principal!;
        if (!Guid.TryParse(user.FindFirstValue("tenant"), out var tenant) || tenant == Guid.Empty || !Guid.TryParse(user.FindFirstValue("sub"), out var actor) || actor == Guid.Empty
            || !user.HasClaim("tenant_host", ctx.Request.Host.Host.ToLowerInvariant().TrimEnd('.'))) ctx.Fail("Signed actor, tenant and host required.");
        return Task.CompletedTask;
    }};
});
builder.Services.AddAuthorization(o =>
{
    foreach (var permission in new[] { "promotion.use", "promotion.read", "promotion.manage" })
        o.AddPolicy(permission, p => p.RequireAuthenticatedUser().RequireClaim("permission", permission).RequireAssertion(c => c.User.FindAll("scope").SelectMany(v => v.Value.Split(' ')).Contains("promotion")));
    o.AddPolicy("promotion.stores", p => p.RequireAuthenticatedUser().RequireAssertion(c => c.User.FindAll("scope").SelectMany(v => v.Value.Split(' ')).Contains("promotion") && c.User.FindAll("permission").Any(p => p.Value is "promotion.use" or "promotion.read" or "promotion.manage")));
});
var app = builder.Build(); PromotionStore.RequireDatabase(Connection(app.Configuration), Expected(app.Configuration));
app.UseExceptionHandler();
app.Use(async (h, next) =>
{
    h.Response.Headers.CacheControl = "no-store";
    try { await next(h); }
    catch (PromotionFault e) { await Results.Problem(statusCode: e.Status, title: e.Message).ExecuteAsync(h); }
    catch (ArgumentException) { await Results.Problem(statusCode: 400, title: "invalid_campaign_input").ExecuteAsync(h); }
    catch (SqlException e) when (e.Number is 2601 or 2627) { await Results.Problem(statusCode: 409, title: "promotion_conflict").ExecuteAsync(h); }
    catch (Exception e) when (e is SqlException or HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException || e is TaskCanceledException && !h.RequestAborted.IsCancellationRequested)
    { await Results.Problem(statusCode: 503, title: "promotion_unavailable").ExecuteAsync(h); }
});
app.UseAuthentication(); app.UseAuthorization();
app.MapGet("/health/live", () => Results.Ok(new { service = "Promotion" }));
app.MapGet("/health/ready", async (CancellationToken token) =>
{
    try
    {
        if (!Uri.TryCreate(app.Configuration["Authentication:Authority"], UriKind.Absolute, out _)) return Results.StatusCode(503);
        await using var c = new SqlConnection(Connection(app.Configuration)); await c.OpenAsync(token);
        await using var cmd = new SqlCommand("SELECT TOP(0) Definition FROM Promotion.Versions; SELECT TOP(0) Held FROM Promotion.Counters; SELECT TOP(0) Document FROM Promotion.Reservations; SELECT TOP(0) Discount FROM Promotion.Redemptions; SELECT TOP(0) Envelope FROM Messaging.Outbox; IF NOT EXISTS(SELECT 1 FROM Promotion.SchemaVersions WHERE Version=1) THROW 51000,'Promotion schema missing',1;", c); await cmd.ExecuteNonQueryAsync(token); return Results.Ok();
    }
    catch { return Results.StatusCode(503); }
});
var api = app.MapGroup("/api/promotions");
api.MapGet("/status", (PromotionSettings settings) => Results.Ok(new { enabled = settings.Enabled })).RequireAuthorization("promotion.stores");
api.MapGet("/stores", async (HttpContext h, PromotionStore store, CancellationToken token) => Results.Ok(new { data = await store.StoresAsync(Actor(h), token) })).RequireAuthorization("promotion.stores");
api.MapGet("/campaigns", async (int? page, HttpContext h, PromotionStore store, CancellationToken token) => Results.Ok(new { data = await store.CampaignsAsync(Actor(h), page ?? 1, token) })).RequireAuthorization("promotion.read");
api.MapPost("/campaigns", async (CampaignSave input, HttpContext h, PromotionStore store, CancellationToken token) => Results.Ok(new { data = await store.SaveCampaignAsync(Actor(h), input, token) })).RequireAuthorization("promotion.manage");
api.MapPost("/preview", async (PromotionPreview input, HttpContext h, PromotionSettings settings, PromotionStore store, IHttpClientFactory factory, CancellationToken token) =>
{
    if (!settings.Enabled) throw new PromotionFault(409, "promotion_disabled");
    if (input.QuoteId == Guid.Empty || input.StoreId == Guid.Empty || input.CustomerId == Guid.Empty) throw new PromotionFault(400, "invalid_promotion_quote");
    Uri Target(string setting, string path)
    {
        if (!Uri.TryCreate(app.Configuration[setting], UriKind.Absolute, out var uri) || uri.Scheme != "https" && !(app.Environment.IsDevelopment() && uri.Scheme == "http" && uri.IsLoopback)) throw new PromotionFault(503, "promotion_snapshot_service_unconfigured");
        return new Uri(uri, path);
    }
    async Task<JsonElement> Snapshot(Uri uri)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri); request.Headers.Host = h.Request.Host.Value;
        request.Headers.TryAddWithoutValidation("Authorization", h.Request.Headers.Authorization.ToString());
        using var response = await factory.CreateClient("snapshots").SendAsync(request, token);
        if (!response.IsSuccessStatusCode) throw new PromotionFault(response.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized ? 403 : response.StatusCode == System.Net.HttpStatusCode.NotFound ? 409 : 503, "promotion_snapshot_unavailable");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        return document.RootElement.GetProperty("data").Clone();
    }
    var quoteTask = Snapshot(Target("Promotion:CatalogBaseUrl", $"/api/catalog/quotes/{input.QuoteId}"));
    var customerTask = Snapshot(Target("Promotion:CustomerBaseUrl", $"/api/customers/{input.CustomerId}/selection"));
    await Task.WhenAll(quoteTask, customerTask);
    var q = await quoteTask; var customer = await customerTask; var actor = Actor(h);
    if (q.GetProperty("id").GetGuid() != input.QuoteId || q.GetProperty("tenantId").GetGuid() != actor.TenantId || q.GetProperty("actorId").GetGuid() != actor.ActorId || q.GetProperty("currency").GetString() != "VND"
        || customer.GetProperty("id").GetGuid() != input.CustomerId || customer.GetProperty("tenantId").GetGuid() != actor.TenantId || !customer.GetProperty("active").GetBoolean()) throw new PromotionFault(409, "promotion_snapshot_invalid");
    return Results.Ok(new { data = await store.PreviewAsync(actor, input, q.GetProperty("total").GetDecimal(), q.GetProperty("expiresAt").GetDateTimeOffset(), token) });
}).RequireAuthorization("promotion.use");
app.MapReportingSourceExport("promotion", "/api/promotions", () => Connection(app.Configuration), new HashSet<string> { "PromotionConfirmed", "PromotionReserved", "PromotionReleased", "PromotionExpired" });
app.Run();
static PromotionActor Actor(HttpContext h) => new(Guid.Parse(h.User.FindFirstValue("tenant")!), Guid.Parse(h.User.FindFirstValue("sub")!), h.User.HasClaim("all_stores", "true"), h.User.FindAll("store").Select(v => int.TryParse(v.Value, out var n) ? n : 0).Where(n => n > 0).ToHashSet());
public partial class Program;
