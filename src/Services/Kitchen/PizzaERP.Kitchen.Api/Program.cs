using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Data.SqlClient;
using PizzaERP.Kitchen.Infrastructure;
using PizzaERP.Messaging.Kafka;
var builder = WebApplication.CreateBuilder(args);
static string Connection(IConfiguration c) => c.GetConnectionString("Kitchen") ?? throw new InvalidOperationException("Configure Kitchen DB.");
static string Expected(IConfiguration c) => c["Kitchen:ExpectedDatabase"] ?? throw new InvalidOperationException("Set Kitchen:ExpectedDatabase.");
if (args.Contains("--initialize-kitchen")) { await KitchenStore.InitializeAsync(Connection(builder.Configuration), Expected(builder.Configuration)); return; }
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 16384);
builder.Services.AddProblemDetails();
builder.Services.AddSingleton(sp => new MessageStore(Connection(sp.GetRequiredService<IConfiguration>())));
builder.Services.AddSingleton(sp => new KitchenStore(sp.GetRequiredService<MessageStore>(), sp.GetRequiredService<IConfiguration>().GetValue("Kitchen:DefaultCapacity", 10)));
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
{
    o.Authority = builder.Configuration["Authentication:Authority"]; o.Audience = "pizza-kitchen"; o.MapInboundClaims = false;
    o.RequireHttpsMetadata = !(builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Authentication:AllowHttpDevelopment"));
    o.TokenValidationParameters = new() { ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true, ClockSkew = TimeSpan.FromSeconds(15) };
    o.Events = new JwtBearerEvents { OnTokenValidated = ctx =>
    {
        if (!ctx.Principal!.HasClaim("tenant_host", ctx.Request.Host.Host.ToLowerInvariant().TrimEnd('.'))) ctx.Fail("Signed tenant host required.");
        return Task.CompletedTask;
    }};
});
builder.Services.AddAuthorization(o =>
{
    foreach (var permission in new[] { "kitchen.read", "kitchen.operate", "kitchen.manage" })
        o.AddPolicy(permission, p => p.RequireAuthenticatedUser().RequireClaim("permission", permission)
            .RequireAssertion(c => c.User.FindAll("scope").SelectMany(v => v.Value.Split(' ')).Contains("kitchen")));
});
var app = builder.Build();
KitchenStore.RequireDatabase(Connection(app.Configuration), Expected(app.Configuration));
app.UseExceptionHandler();
app.Use(async (http, next) =>
{
    http.Response.Headers.CacheControl = "no-store";
    try { await next(http); }
    catch (KitchenFault e) { await Results.Problem(statusCode: e.Status, title: e.Message).ExecuteAsync(http); }
    catch (SqlException) { await Results.Problem(statusCode: 503, title: "kitchen_unavailable").ExecuteAsync(http); }
});
app.UseAuthentication(); app.UseAuthorization();
app.MapGet("/health/live", () => Results.Ok(new { service = "Kitchen" }));
app.MapGet("/health/ready", async (CancellationToken token) =>
{
    try
    {
        if (!Uri.TryCreate(app.Configuration["Authentication:Authority"], UriKind.Absolute, out _)) return Results.StatusCode(503);
        await using var c = new SqlConnection(Connection(app.Configuration)); await c.OpenAsync(token);
        await using var cmd = new SqlCommand("SELECT TOP(0) OrderId FROM Kitchen.Tickets; SELECT TOP(0) Capacity FROM Kitchen.Stations; SELECT TOP(0) Envelope FROM Messaging.Outbox; IF NOT EXISTS(SELECT 1 FROM Kitchen.SchemaVersions WHERE Version=1) THROW 51000,'Kitchen schema missing',1;", c);
        await cmd.ExecuteNonQueryAsync(token); return Results.Ok();
    }
    catch { return Results.StatusCode(503); }
});
var api = app.MapGroup("/api/kitchen/stores/{store:guid}");
app.MapGet("/api/kitchen/stores", async (HttpContext h, KitchenStore repo, CancellationToken token) => Results.Ok(await repo.StationsAsync(Actor(h.User), token))).RequireAuthorization("kitchen.read");
api.MapGet("/tickets", async (Guid store, HttpContext h, KitchenStore repo, CancellationToken token) => Results.Ok(await repo.ListAsync(Actor(h.User), store, token))).RequireAuthorization("kitchen.read");
api.MapGet("/tickets/{order:guid}", async (Guid store, Guid order, HttpContext h, KitchenStore repo, CancellationToken token) =>
    await repo.FindAsync(Actor(h.User), store, order, token) is { } value ? Results.Ok(value) : Results.NotFound()).RequireAuthorization("kitchen.read");
api.MapGet("/capacity", async (Guid store, HttpContext h, KitchenStore repo, CancellationToken token) => Results.Ok(await repo.StationAsync(Actor(h.User), store, token))).RequireAuthorization("kitchen.read");
api.MapPut("/capacity", async (Guid store, KitchenCapacity input, HttpContext h, KitchenStore repo, CancellationToken token) =>
{ await repo.SetCapacityAsync(Actor(h.User), store, input, token); return Results.Ok(); }).RequireAuthorization("kitchen.manage");
foreach (var handOver in new[] { false, true })
{
    var action = handOver;
    api.MapPost("/tickets/{order:guid}/" + (action ? "hand-over" : "ready"), async (Guid store, Guid order, KitchenAdvance input, HttpContext h, KitchenStore repo, CancellationToken token) =>
        Results.Ok(await repo.AdvanceAsync(Actor(h.User), store, order, input.ExpectedVersion, action, token))).RequireAuthorization("kitchen.operate");
}
app.Run();
static KitchenActor Actor(ClaimsPrincipal user)
{
    if (!Guid.TryParse(user.FindFirstValue("tenant"), out var tenant) || tenant == Guid.Empty || !Guid.TryParse(user.FindFirstValue("sub"), out var actor) || actor == Guid.Empty)
        throw new KitchenFault(403, "kitchen_actor_required");
    return new(tenant, actor, user.HasClaim("all_stores", "true"), user.FindAll("store").Select(c => int.TryParse(c.Value, out var n) ? n : 0).Where(n => n > 0).ToHashSet());
}
public sealed record KitchenAdvance(long ExpectedVersion);
public partial class Program;
