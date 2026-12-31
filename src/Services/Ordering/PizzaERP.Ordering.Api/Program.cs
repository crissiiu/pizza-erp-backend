using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Data.SqlClient;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Ordering.Domain;
using PizzaERP.Ordering.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
static string Connection(IConfiguration config) => config.GetConnectionString("Ordering") ?? throw new InvalidOperationException("Configure Ordering DB.");
static string Expected(IConfiguration config) => config["Ordering:ExpectedDatabase"] ?? throw new InvalidOperationException("Set expected Ordering database.");
if (args.Contains("--initialize-ordering")) { await CheckoutStore.InitializeAsync(Connection(builder.Configuration), Expected(builder.Configuration)); return; }
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 16384);
builder.Services.AddProblemDetails();
builder.Services.AddSingleton(sp => new MessageStore(Connection(sp.GetRequiredService<IConfiguration>())));
builder.Services.AddSingleton<CheckoutStore>();
builder.Services.AddHttpClient("catalog", client => { client.Timeout = TimeSpan.FromSeconds(3); client.MaxResponseContentBufferSize = 1048576; })
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddHttpClient("customer", client => { client.Timeout = TimeSpan.FromSeconds(3); client.MaxResponseContentBufferSize = 16384; })
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
{
    o.Authority = builder.Configuration["Authentication:Authority"] ?? throw new InvalidOperationException("Configure issuer.");
    o.Audience = "pizza-ordering"; o.MapInboundClaims = false;
    o.RequireHttpsMetadata = !(builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Authentication:AllowHttpDevelopment"));
    o.TokenValidationParameters = new() { ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true, ClockSkew = TimeSpan.FromSeconds(15) };
    o.Events = new JwtBearerEvents { OnTokenValidated = ctx =>
    {
        if (!Guid.TryParse(ctx.Principal?.FindFirstValue("tenant"), out var tenant) || tenant == Guid.Empty
            || !Guid.TryParse(ctx.Principal?.FindFirstValue("sub"), out var actor) || actor == Guid.Empty
            || !ctx.Principal!.HasClaim("tenant_host", ctx.Request.Host.Host.ToLowerInvariant().TrimEnd('.')))
            ctx.Fail("Signed actor and tenant host required.");
        return Task.CompletedTask;
    }};
});
builder.Services.AddAuthorization(o => o.AddPolicy("ordering", p => p.RequireAuthenticatedUser()
    .RequireClaim("permission", "ordering.checkout").RequireAssertion(c => c.User.FindAll("scope").SelectMany(x => x.Value.Split(' ')).Contains("ordering"))));
builder.Services.AddAuthorization(o => o.AddPolicy("ordering.delivery", p => p.RequireClaim("permission", "ordering.delivery")));
var app = builder.Build();
var connection = Connection(app.Configuration);
CheckoutStore.RequireDatabase(connection, Expected(app.Configuration));
app.Use(async (http, next) =>
{
    http.Response.Headers.CacheControl = "no-store";
    try { await next(http); }
    catch (CheckoutFault e) { await Results.Problem(statusCode: e.Status, title: e.Message).ExecuteAsync(http); }
    catch (Exception e) when (e is ArgumentException or JsonException or FormatException or OverflowException)
    { await Results.Problem(statusCode: 400, title: "invalid_checkout_input").ExecuteAsync(http); }
    catch (InvalidOperationException) { await Results.Problem(statusCode: 409, title: "checkout_transition_conflict").ExecuteAsync(http); }
    catch (Exception e) when (e is HttpRequestException or SqlException or TaskCanceledException && !http.RequestAborted.IsCancellationRequested)
    { await Results.Problem(statusCode: 503, title: "checkout_dependency_unavailable").ExecuteAsync(http); }
});
app.UseAuthentication(); app.UseAuthorization();
app.MapGet("/health/live", () => Results.Ok(new { service = "Ordering" }));
app.MapGet("/health/ready", async (CancellationToken token) =>
{
    try
    {
        await using var c = new SqlConnection(connection); await c.OpenAsync(token);
        await using var cmd = new SqlCommand("SELECT TOP(0) Document FROM Ordering.Checkouts; SELECT TOP(0) MessageId FROM Ordering.CheckoutEffects; SELECT TOP(0) IdempotencyKey FROM Ordering.AbandonedKeys; SELECT TOP(0) Snapshot FROM Ordering.StoreProjection; SELECT TOP(0) Envelope FROM Messaging.Outbox;", c);
        await cmd.ExecuteNonQueryAsync(token); return Results.Ok();
    }
    catch { return Results.StatusCode(503); }
});
var api = app.MapGroup("/api/ordering/orders").RequireAuthorization("ordering");
api.MapGet("/capabilities", () => Results.Ok(new { codEnabled = app.Configuration.GetValue("Ordering:CodEnabled", true), promotionEnabled = app.Configuration.GetValue<bool>("Ordering:PromotionEnabled"), onlinePaymentsEnabled = app.Configuration.GetValue<bool>("Ordering:OnlinePaymentsEnabled") }));
api.MapPost("/abandon", async (HttpContext http, CheckoutStore store, CancellationToken token) =>
{
    if (http.Request.Headers["Idempotency-Key"].Count != 1) throw new CheckoutFault(400, "idempotency_key_required");
    var previous = await store.AbandonAsync(Tenant(http), Actor(http), http.Request.Headers["Idempotency-Key"].ToString(), token);
    if (previous is null) return Results.NoContent();
    await store.DemandStoreAsync(Tenant(http), previous.StoreId, Stores(http), token, http.User.HasClaim("all_stores", "true"));
    return Results.Ok(View(previous));
});
api.MapPost("/{id:guid}/delivered", async (Guid id, DeliveryConfirmation input, HttpContext http, CheckoutStore store, CancellationToken token) =>
{
    var current = await store.FindAsync(Tenant(http), Actor(http), id, token) ?? throw new CheckoutFault(404, "order_not_found");
    await store.DemandStoreAsync(Tenant(http), current.StoreId, Stores(http), token, http.User.HasClaim("all_stores", "true"));
    return Results.Ok(View(await store.DeliveredAsync(Tenant(http), Actor(http), id, input.ExpectedVersion, token)));
}).RequireAuthorization("ordering.delivery");
api.MapGet("/{id:guid}", async (Guid id, HttpContext http, CheckoutStore store, CancellationToken token) =>
{
    var s = await store.FindAsync(Tenant(http), Actor(http), id, token);
    if (s is null) return Results.NotFound();
    await store.DemandStoreAsync(Tenant(http), s.StoreId, Stores(http), token, http.User.HasClaim("all_stores", "true"));
    return Results.Ok(View(s));
});
api.MapPost("/{id:guid}/cancel", async (Guid id, HttpContext http, CheckoutStore store, CancellationToken token) =>
{
    var s = await store.FindAsync(Tenant(http), Actor(http), id, token) ?? throw new CheckoutFault(404, "order_not_found");
    await store.DemandStoreAsync(Tenant(http), s.StoreId, Stores(http), token, http.User.HasClaim("all_stores", "true"));
    return Results.Ok(View(await store.CancelAsync(Tenant(http), Actor(http), id, token)));
});
api.MapPost("/", async (CheckoutRequest input, HttpContext http, CheckoutStore store, IHttpClientFactory factory, CancellationToken token) =>
{
    if (http.Request.Headers["Idempotency-Key"].Count != 1) throw new CheckoutFault(400, "idempotency_key_required");
    var key = http.Request.Headers["Idempotency-Key"].ToString();
    // A retry must still work after its original Catalog quote expires or Catalog is offline.
    var previous = await store.RetryAsync(Tenant(http), Actor(http), key, input, token);
    if (previous is not null)
    {
        await store.DemandStoreAsync(Tenant(http), previous.StoreId, Stores(http), token, http.User.HasClaim("all_stores", "true"));
        return Results.Accepted($"/api/ordering/orders/{previous.Id}", View(previous));
    }
    if (input.PaymentMethod == "cod" && !app.Configuration.GetValue("Ordering:CodEnabled", true))
        throw new CheckoutFault(409, "cod_not_qualified");
    if (input.PaymentMethod == "vnpay" && !app.Configuration.GetValue<bool>("Ordering:OnlinePaymentsEnabled"))
        throw new CheckoutFault(409, "online_payment_deferred");
    if (input.Promotion is not null && !app.Configuration.GetValue<bool>("Ordering:PromotionEnabled")) throw new CheckoutFault(409, "promotion_disabled");
    if (input.CustomerId is { } customerId)
    {
        var customerUri = new Uri(app.Configuration["Ordering:CustomerBaseUrl"] ?? throw new CheckoutFault(503, "customer_service_unconfigured"));
        if (customerUri.Scheme != "https" && !(app.Environment.IsDevelopment() && customerUri.Scheme == "http" && customerUri.IsLoopback)) throw new CheckoutFault(503, "customer_requires_tls");
        using var selection = new HttpRequestMessage(HttpMethod.Get, new Uri(customerUri, $"/api/customers/{customerId}/selection"));
        selection.Headers.Host = http.Request.Host.Value; selection.Headers.TryAddWithoutValidation("Authorization", http.Request.Headers.Authorization.ToString());
        using var selected = await factory.CreateClient("customer").SendAsync(selection, token);
        if (!selected.IsSuccessStatusCode) throw new CheckoutFault(selected.StatusCode == System.Net.HttpStatusCode.NotFound ? 409 : selected.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized ? 403 : 503, "customer_selection_unavailable");
        using var customerDocument = JsonDocument.Parse(await selected.Content.ReadAsStringAsync(token)); var customer = customerDocument.RootElement.GetProperty("data");
        if (customer.GetProperty("id").GetGuid() != customerId || customer.GetProperty("tenantId").GetGuid() != Tenant(http) || !customer.GetProperty("active").GetBoolean()) throw new CheckoutFault(409, "customer_selection_invalid");
    }
    var uri = new Uri(app.Configuration["Ordering:CatalogBaseUrl"] ?? throw new InvalidOperationException("Configure Catalog base URL."));
    if (uri.Scheme != "https" && !(app.Environment.IsDevelopment() && uri.Scheme == "http" && uri.IsLoopback))
        throw new InvalidOperationException("Catalog requires TLS, or loopback HTTP in development.");
    using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(uri, $"/api/catalog/quotes/{input.QuoteId}"));
    request.Headers.Host = http.Request.Host.Value;
    // Issuer must grant both audiences and Catalog permission. A wrong audience fails closed at Catalog.
    request.Headers.TryAddWithoutValidation("Authorization", http.Request.Headers.Authorization.ToString());
    using var response = await factory.CreateClient("catalog").SendAsync(request, token);
    if (!response.IsSuccessStatusCode) throw new CheckoutFault(response.StatusCode is System.Net.HttpStatusCode.NotFound ? 409 : 503, "catalog_quote_unavailable");
    using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
    var q = document.RootElement.GetProperty("data");
    var lines = q.GetProperty("lines").EnumerateArray().Select(l => new CheckoutLine(l.GetProperty("productId").GetInt32(),
        l.GetProperty("variantId").GetInt32(), l.GetProperty("productName").GetString()!, l.GetProperty("quantity").GetInt32(),
        l.GetProperty("unitPrice").GetDecimal(), l.GetProperty("recipeVersion").GetGuid())).ToArray();
    var quote = new CheckoutQuote(q.GetProperty("id").GetGuid(), q.GetProperty("tenantId").GetGuid(), q.GetProperty("actorId").GetGuid(),
        q.GetProperty("expiresAt").GetDateTimeOffset(), q.GetProperty("currency").GetString()!, q.GetProperty("total").GetDecimal(), lines);
    var state = await store.CreateAsync(Tenant(http), Actor(http), key, input, quote, Stores(http), token, http.User.HasClaim("all_stores", "true"));
    return Results.Accepted($"/api/ordering/orders/{state.Id}", View(state));
});
app.MapReportingSourceExport("ordering", "/api/ordering/orders", () => Connection(app.Configuration), new HashSet<string> { "OrderConfirmed", "OrderReady", "OrderOutForDelivery", "OrderCompleted", "OrderCancelled" });
app.Run();
static Guid Tenant(HttpContext h) => Guid.Parse(h.User.FindFirstValue("tenant")!);
static Guid Actor(HttpContext h) => Guid.Parse(h.User.FindFirstValue("sub")!);
static HashSet<int> Stores(HttpContext h) => h.User.FindAll("store").Select(c => int.TryParse(c.Value, out var n) ? n : 0).Where(n => n > 0).ToHashSet();
static object View(CheckoutProcess s) => new { s.Id, s.StoreId, state = s.Phase.ToString(), s.Version, s.Deadline, total = s.PayableTotal, grossTotal = s.Quote.Total, discount = s.PromotionDiscount, s.Quote.Currency, s.CashOnDelivery, s.Fulfillment, s.Delivery, s.CustomerId, s.Promotion, s.PromotionExpiresAt };
public sealed record DeliveryConfirmation(long ExpectedVersion);
public partial class Program;
