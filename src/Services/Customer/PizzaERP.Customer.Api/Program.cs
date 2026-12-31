using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Data.SqlClient;
using PizzaERP.Customer.Application;
using PizzaERP.Customer.Infrastructure;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Observability;
using OpenTelemetry.Metrics;
var builder = WebApplication.CreateBuilder(args);
builder.AddPizzaTelemetry("pizza-customer-api");
builder.Services.AddOpenTelemetry().WithMetrics(m => m.AddMeter("PizzaERP.Customer"));
static string Connection(IConfiguration c) => c.GetConnectionString("Customer") ?? throw new InvalidOperationException("Configure Customer DB.");
static string Expected(IConfiguration c) => c["Customer:ExpectedDatabase"] ?? throw new InvalidOperationException("Set Customer:ExpectedDatabase.");
if (args.Contains("--initialize-customer")) { await CustomerStore.InitializeAsync(Connection(builder.Configuration), Expected(builder.Configuration)); return; }
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 16384);
builder.Services.AddProblemDetails();
builder.Services.AddSingleton(sp => new MessageStore(Connection(sp.GetRequiredService<IConfiguration>())));
builder.Services.AddSingleton(sp => new CustomerSettings(sp.GetRequiredService<IConfiguration>().GetValue<bool>("Customer:LoyaltyEnabled")));
builder.Services.AddSingleton<CustomerStore>();
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
{
    o.Authority = builder.Configuration["Authentication:Authority"]; o.Audience = "pizza-customer"; o.MapInboundClaims = false;
    o.RequireHttpsMetadata = !(builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Authentication:AllowHttpDevelopment"));
    o.TokenValidationParameters = new() { ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true, ClockSkew = TimeSpan.FromSeconds(15) };
    o.Events = new JwtBearerEvents { OnTokenValidated = ctx =>
    {
        if (!Guid.TryParse(ctx.Principal!.FindFirstValue("tenant"), out var tenant) || tenant == Guid.Empty
            || !Guid.TryParse(ctx.Principal!.FindFirstValue("sub"), out var actor) || actor == Guid.Empty
            || !ctx.Principal!.HasClaim("tenant_host", ctx.Request.Host.Host.ToLowerInvariant().TrimEnd('.'))) ctx.Fail("Signed tenant host and actor required.");
        return Task.CompletedTask;
    }};
});
builder.Services.AddAuthorization(o =>
{
    o.AddPolicy("customer.select", p => p.RequireAuthenticatedUser().RequireAssertion(c => c.User.FindAll("scope").SelectMany(v => v.Value.Split(' ')).Contains("customer") && (c.User.HasClaim("permission", "customer.read") || c.User.HasClaim("permission", "customer.self"))));
    foreach (var permission in new[] { "customer.self", "customer.read", "customer.write", "customer.loyalty", "customer.export", "customer.anonymize" })
        o.AddPolicy(permission, p => p.RequireAuthenticatedUser().RequireClaim("permission", permission)
            .RequireAssertion(c => c.User.FindAll("scope").SelectMany(v => v.Value.Split(' ')).Contains("customer")));
});
var app = builder.Build(); CustomerStore.RequireDatabase(Connection(app.Configuration), Expected(app.Configuration));
app.UseExceptionHandler();
app.Use(async (http, next) =>
{
    http.Response.Headers.CacheControl = "no-store";
    try { await next(http); }
    catch (CustomerFault e) { await Results.Problem(statusCode: e.Status, title: e.Message).ExecuteAsync(http); }
    catch (SqlException e) when (e.Number is 2601 or 2627) { await Results.Problem(statusCode: 409, title: "customer_conflict").ExecuteAsync(http); }
    catch (SqlException) { await Results.Problem(statusCode: 503, title: "customer_unavailable").ExecuteAsync(http); }
});
app.UseAuthentication(); app.UseAuthorization();
app.MapGet("/health/live", () => Results.Ok(new { service = "Customer" }));
app.MapGet("/health/ready", async (CancellationToken token) =>
{
    try
    {
        if (!Uri.TryCreate(app.Configuration["Authentication:Authority"], UriKind.Absolute, out _)) return Results.StatusCode(503);
        await using var c = new SqlConnection(Connection(app.Configuration)); await c.OpenAsync(token);
        await using var cmd = new SqlCommand("SELECT TOP(0) Id FROM Customer.Profiles; SELECT TOP(0) Points FROM Customer.Ledger; SELECT TOP(0) Balance FROM Customer.Accounts; SELECT TOP(0) VndPerPoint FROM Customer.Rules; SELECT TOP(0) Credited FROM Customer.OrderEffects; SELECT TOP(0) Amount FROM Customer.MoneyFacts; SELECT TOP(0) Envelope FROM Messaging.Outbox; IF NOT EXISTS(SELECT 1 FROM Customer.SchemaVersions WHERE Version=1) THROW 51000,'Customer schema missing',1;", c);
        await cmd.ExecuteNonQueryAsync(token); return Results.Ok();
    }
    catch { return Results.StatusCode(503); }
});
var api = app.MapGroup("/api/customers");
api.MapGet("/me", async (HttpContext h, CustomerStore repo, CancellationToken token) =>
    await repo.FindAsync(Actor(h), null, token) is { } value ? Results.Ok(new { data = value }) : Results.NotFound()).RequireAuthorization("customer.self");
api.MapPost("/me", async (CustomerCreate input, HttpContext h, CustomerStore repo, CancellationToken token) => Results.Ok(new { data = await repo.CreateAsync(Actor(h), input, true, token) })).RequireAuthorization("customer.self");
api.MapPut("/me", async (CustomerInput input, HttpContext h, CustomerStore repo, CancellationToken token) =>
{
    var own = await repo.FindAsync(Actor(h), null, token) ?? throw new CustomerFault(404, "customer_not_found");
    return Results.Ok(new { data = await repo.UpdateAsync(Actor(h), own.Id, input, false, token) });
}).RequireAuthorization("customer.self");
api.MapGet("/me/history", async (int? page, HttpContext h, CustomerStore repo, CancellationToken token) =>
{
    var own = await repo.FindAsync(Actor(h), null, token) ?? throw new CustomerFault(404, "customer_not_found");
    return Results.Ok(new { data = await repo.HistoryAsync(Actor(h), own.Id, token, page ?? 1) });
}).RequireAuthorization("customer.self");
api.MapGet("/", async (int? page, HttpContext h, CustomerStore repo, CancellationToken token) => Results.Ok(new { data = await repo.ListAsync(Actor(h), page ?? 1, token) })).RequireAuthorization("customer.read");
api.MapPost("/", async (CustomerCreate input, HttpContext h, CustomerStore repo, CancellationToken token) => Results.Ok(new { data = await repo.CreateAsync(Actor(h), input, false, token) })).RequireAuthorization("customer.write");
api.MapGet("/{id:guid}", async (Guid id, HttpContext h, CustomerStore repo, CancellationToken token) =>
    await repo.FindAsync(Actor(h), id, token) is { Anonymized: false } value ? Results.Ok(new { data = value }) : Results.NotFound()).RequireAuthorization("customer.read");
api.MapPut("/{id:guid}", async (Guid id, CustomerInput input, HttpContext h, CustomerStore repo, CancellationToken token) => Results.Ok(new { data = await repo.UpdateAsync(Actor(h), id, input, false, token) })).RequireAuthorization("customer.write");
api.MapGet("/{id:guid}/selection", async (Guid id, HttpContext h, CustomerStore repo, CancellationToken token) =>
{
    var actor = Actor(h); var profile = await repo.FindAsync(actor, id, token);
    if (profile is null || profile.Anonymized || !h.User.HasClaim("permission", "customer.read") && profile.AccountId != actor.ActorId) return Results.NotFound();
    return Results.Ok(new { data = new { id = profile.Id, tenantId = actor.TenantId, profile.Version, active = true } });
}).RequireAuthorization("customer.select");
api.MapGet("/{id:guid}/history", async (Guid id, int? page, HttpContext h, CustomerStore repo, CancellationToken token) => Results.Ok(new { data = await repo.HistoryAsync(Actor(h), id, token, page ?? 1) })).RequireAuthorization("customer.read");
api.MapGet("/{id:guid}/export", async (Guid id, int? page, HttpContext h, CustomerStore repo, CancellationToken token) =>
{
    var profile = await repo.FindAsync(Actor(h), id, token) ?? throw new CustomerFault(404, "customer_not_found");
    await repo.RecordExportAsync(Actor(h), id, token);
    return Results.Ok(new { data = new { profile, ledger = await repo.HistoryAsync(Actor(h), id, token, page ?? 1), page = page ?? 1, pageSize = 200 } });
}).RequireAuthorization("customer.export");
api.MapPost("/{id:guid}/anonymize", async (Guid id, CustomerVersion input, HttpContext h, CustomerStore repo, CancellationToken token) => Results.Ok(new { data = await repo.UpdateAsync(Actor(h), id, new("", null, null, input.ExpectedVersion), true, token) })).RequireAuthorization("customer.anonymize");
api.MapGet("/loyalty/rule", async (HttpContext h, CustomerStore repo, CustomerSettings settings, CancellationToken token) => Results.Ok(new { data = await repo.RuleAsync(Actor(h).TenantId, token), enabled = settings.LoyaltyEnabled })).RequireAuthorization("customer.read");
api.MapPut("/loyalty/rule", async (LoyaltyRuleInput input, HttpContext h, CustomerStore repo, CancellationToken token) => Results.Ok(new { data = await repo.ConfigureRuleAsync(Actor(h), input, token) })).RequireAuthorization("customer.loyalty");
foreach (var spending in new[] { true, false })
{
    var spend = spending;
    api.MapPost("/{id:guid}/" + (spend ? "spend" : "adjust"), async (Guid id, LoyaltyCommand input, HttpContext h, CustomerStore repo, CancellationToken token) => Results.Ok(new { data = await repo.ChangePointsAsync(Actor(h), id, input, spend, token) })).RequireAuthorization("customer.loyalty");
}
app.MapReportingSourceExport("customer", "/api/customers", () => Connection(app.Configuration), new HashSet<string> { "LoyaltyChanged.v1" });
app.Run();
static CustomerActor Actor(HttpContext h) => new(Guid.Parse(h.User.FindFirstValue("tenant")!), Guid.Parse(h.User.FindFirstValue("sub")!));
public sealed record CustomerVersion(long ExpectedVersion);
public partial class Program;
