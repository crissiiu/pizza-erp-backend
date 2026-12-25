using System.Security.Claims;
using System.Text.Json;
using PizzaERP.Messaging.Kafka;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Data.SqlClient;
using PizzaERP.Store.Application;
using PizzaERP.Store.Domain;
using PizzaERP.Store.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
if (args.Contains("--initialize-store"))
{
    await StoreDatabase.InitializeAsync(Connection(builder.Configuration), builder.Configuration["Store:ExpectedDatabase"] ?? throw new InvalidOperationException("Set Store:ExpectedDatabase."));
    return;
}
if (args.Contains("--import-store"))
{
    var importConnection = Connection(builder.Configuration);
    StoreDatabase.RequireDatabase(importConnection, builder.Configuration["Store:ExpectedDatabase"] ?? throw new InvalidOperationException("Set Store:ExpectedDatabase."));
    if (!builder.Configuration.GetValue<bool>("Store:SourceWriterStopped")) throw new InvalidOperationException("Stop the legacy writer; set Store:SourceWriterStopped explicitly for offline import.");
    var tenant = Guid.Parse(builder.Configuration["Store:ImportTenant"] ?? throw new InvalidOperationException("Set Store:ImportTenant."));
    var file = builder.Configuration["Store:ImportFile"] ?? throw new InvalidOperationException("Set Store:ImportFile to the reviewed snapshot mapping JSON.");
    var snapshots = JsonSerializer.Deserialize<StoreSnapshot[]>(await File.ReadAllTextAsync(file), IntegrationMessage.Json) ?? throw new InvalidDataException("Import file required.");
    await new StoreRepository(importConnection, TimeProvider.System).ImportAsync(new(tenant, true, []), snapshots);
    Console.WriteLine($"Imported {snapshots.Length} closed branches with preserved StoreNumber mappings.");
    return;
}
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 65536);
builder.Services.AddProblemDetails();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IStoreRepository>(s => new StoreRepository(Connection(s.GetRequiredService<IConfiguration>()), s.GetRequiredService<TimeProvider>()));
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
{
    o.Authority = builder.Configuration["Authentication:Authority"] ?? throw new InvalidOperationException("Configure Authentication:Authority.");
    o.Audience = "pizza-store";
    o.MapInboundClaims = false;
    o.RequireHttpsMetadata = !(builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Authentication:AllowHttpDevelopment"));
    o.TokenValidationParameters = new() { ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true, ClockSkew = TimeSpan.FromSeconds(15) };
    o.Events = new JwtBearerEvents { OnTokenValidated = context =>
    {
        var host = context.HttpContext.Request.Host.Host.ToLowerInvariant().TrimEnd('.');
        if (!Guid.TryParse(context.Principal?.FindFirstValue("tenant"), out var tenant) || tenant == Guid.Empty
            || !context.Principal!.HasClaim("tenant_host", host)) context.Fail("Signed tenant host required.");
        return Task.CompletedTask;
    } };
});
builder.Services.AddAuthorization(o =>
{
    foreach (var permission in new[] { "store.read", "store.write" })
        o.AddPolicy(permission, p => p.RequireAuthenticatedUser().RequireAssertion(c =>
            c.User.FindAll("scope").SelectMany(s => s.Value.Split(' ')).Contains("store")
            && (c.User.HasClaim("permission", permission) || c.User.HasClaim("permission", "tenant.stores"))));
});
var app = builder.Build();
app.Use(async (http, next) =>
{
    http.Response.Headers.CacheControl = "no-store";
    try { await next(http); }
    catch (StoreFault e) { await Results.Problem(statusCode: e.Status, title: e.Code).ExecuteAsync(http); }
    catch (ArgumentException) { await Results.Problem(statusCode: 400, title: "invalid_store").ExecuteAsync(http); }
    catch (SqlException e) { app.Logger.LogError(e, "Store SQL unavailable"); await Results.Problem(statusCode: 503, title: "store_unavailable").ExecuteAsync(http); }
});
app.UseAuthentication(); app.UseAuthorization();
app.MapGet("/health/live", () => Results.Ok(new { service = "store" }));
app.MapGet("/health/ready", async (IConfiguration config, CancellationToken token) =>
{
    try
    {
        await using var c = new SqlConnection(Connection(config)); await c.OpenAsync(token);
        await using var cmd = new SqlCommand("SELECT TOP(0) Snapshot,Version,VerifiedAt FROM Store.Branches; SELECT TOP(0) Envelope FROM Messaging.Outbox", c);
        await cmd.ExecuteNonQueryAsync(token); return Results.Ok();
    }
    catch { return Results.StatusCode(503); }
});
var api = app.MapGroup("/api/stores");
api.MapGet("/", async (HttpContext http, IStoreRepository repo, CancellationToken token) =>
    Results.Ok(new { data = await repo.ListAsync(StoreActor.From(http.User), token) })).RequireAuthorization("store.read");
api.MapGet("/directory", async (HttpContext http, IStoreRepository repo, CancellationToken token) =>
    Results.Ok(new { data = (await repo.ListAsync(StoreActor.From(http.User), token)).Select(s => new { storeId = s.StoreNumber, storeCode = s.Definition.Code, storeName = s.Definition.Name }) })).RequireAuthorization("store.read");
api.MapGet("/{id:guid}", async (Guid id, HttpContext http, IStoreRepository repo, CancellationToken token) =>
    Respond(http, await repo.GetAsync(StoreActor.From(http.User), id, token))).RequireAuthorization("store.read");
api.MapPost("/", async (StoreDefinitionInput input, HttpContext http, IStoreRepository repo, CancellationToken token) =>
{
    var store = await repo.CreateAsync(StoreActor.From(http.User), input.ToDomain(), token);
    http.Response.Headers.ETag = $"\"{store.Version}\"";
    return Results.Created($"/api/stores/{store.Id}", new { data = store });
}).RequireAuthorization("store.write");
api.MapPut("/{id:guid}", async (Guid id, StoreDefinitionInput input, HttpContext http, IStoreRepository repo, CancellationToken token) =>
    Respond(http, await repo.ChangeAsync(StoreActor.From(http.User), id, Expected(http), input.ToDomain(), null, token))).RequireAuthorization("store.write");
api.MapPut("/{id:guid}/status", async (Guid id, StoreStatusInput input, HttpContext http, IStoreRepository repo, CancellationToken token) =>
    Respond(http, await repo.ChangeAsync(StoreActor.From(http.User), id, Expected(http), null, input.IsOpen, token))).RequireAuthorization("store.write");
api.MapGet("/{id:guid}/availability", async (Guid id, string capability, HttpContext http, IStoreRepository repo, TimeProvider clock, CancellationToken token) =>
{
    var store = await repo.GetAsync(StoreActor.From(http.User), id, token);
    var rejection = store.Rejection(clock.GetUtcNow(), capability);
    return Results.Ok(new { storeId = id, store.Version, acceptsOrders = rejection is null, reason = rejection });
}).RequireAuthorization("store.read");
app.Run();

static string Connection(IConfiguration config) => config.GetConnectionString("Store") ?? throw new InvalidOperationException("Configure ConnectionStrings:Store.");
static long Expected(HttpContext http)
{
    var etag = http.Request.Headers.IfMatch.ToString();
    if (string.IsNullOrEmpty(etag)) throw new StoreFault(428, "if_match_required");
    if (etag.Length < 3 || etag[0] != '"' || etag[^1] != '"' || !long.TryParse(etag[1..^1], out var version) || version < 1)
        throw new StoreFault(400, "invalid_if_match");
    return version;
}
static IResult Respond(HttpContext http, StoreSnapshot store)
{
    http.Response.Headers.ETag = $"\"{store.Version}\""; return Results.Ok(new { data = store });
}
public sealed record StoreStatusInput([property: System.Text.Json.Serialization.JsonRequired] bool IsOpen);
public partial class Program;
