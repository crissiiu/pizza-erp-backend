using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Data.SqlClient;
using OpenTelemetry.Metrics;
using PizzaERP.Notification.Application;
using PizzaERP.Notification.Infrastructure;
using PizzaERP.Observability;
var builder = WebApplication.CreateBuilder(args);
builder.AddPizzaTelemetry("pizza-notification-api");
static string Connection(IConfiguration c) => c.GetConnectionString("Notification") ?? throw new InvalidOperationException("Configure Notification DB.");
static string Expected(IConfiguration c) => c["Notification:ExpectedDatabase"] ?? throw new InvalidOperationException("Set Notification:ExpectedDatabase.");
if (args.Contains("--initialize-notification")) { await NotificationStore.InitializeAsync(Connection(builder.Configuration), Expected(builder.Configuration)); return; }
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 16384);
builder.Services.AddProblemDetails(); builder.Services.AddNotificationCore(builder.Configuration);
builder.Services.AddOpenTelemetry().WithMetrics(m => m.AddMeter("PizzaERP.Notification"));
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
{
    o.Authority = builder.Configuration["Authentication:Authority"]; o.Audience = "pizza-notification"; o.MapInboundClaims = false;
    o.RequireHttpsMetadata = !(builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Authentication:AllowHttpDevelopment"));
    o.TokenValidationParameters = new() { ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true, ClockSkew = TimeSpan.FromSeconds(15) };
    o.Events = new JwtBearerEvents { OnTokenValidated = ctx =>
    {
        var user = ctx.Principal!;
        if (!Guid.TryParse(user.FindFirstValue("tenant"), out var tenant) || tenant == Guid.Empty || !Guid.TryParse(user.FindFirstValue("sub"), out var actor) || actor == Guid.Empty || !user.HasClaim("tenant_host", ctx.Request.Host.Host.ToLowerInvariant().TrimEnd('.'))) ctx.Fail("Signed actor, tenant and host required.");
        return Task.CompletedTask;
    }};
});
builder.Services.AddAuthorization(o =>
{
    foreach (var permission in new[] { "notification.read", "notification.manage", "notification.templates" })
        o.AddPolicy(permission, p => p.RequireAuthenticatedUser().RequireClaim("permission", permission).RequireAssertion(c => c.User.FindAll("scope").SelectMany(v => v.Value.Split(' ')).Contains("notification")));
});
var app = builder.Build();
app.UseExceptionHandler();
app.Use(async (h, next) =>
{
    h.Response.Headers.CacheControl = "no-store";
    try { await next(h); }
    catch (NotificationFault e) { await Results.Problem(statusCode: e.Status, title: e.Message).ExecuteAsync(h); }
    catch (SqlException e) when (e.Number is 2601 or 2627) { await Results.Problem(statusCode: 409, title: "notification_conflict").ExecuteAsync(h); }
    catch (Exception e) when (e is SqlException or CryptographicException) { await Results.Problem(statusCode: 503, title: "notification_unavailable").ExecuteAsync(h); }
});
app.UseAuthentication(); app.UseAuthorization();
app.MapGet("/health/live", () => Results.Ok(new { service = "Notification" }));
app.MapGet("/health/ready", async (CancellationToken token) =>
{
    try
    {
        if (!Uri.TryCreate(app.Configuration["Authentication:Authority"], UriKind.Absolute, out _) || !Directory.Exists(app.Configuration["Notification:KeyDirectory"])) return Results.StatusCode(503);
        await using var c = new SqlConnection(Connection(app.Configuration)); await c.OpenAsync(token);
        await using var cmd = new SqlCommand("SELECT TOP(0) Id,RunAttempts FROM Notification.Intents; SELECT TOP(0) Version FROM Notification.Preferences; SELECT TOP(0) Stage FROM Notification.Attempts; SELECT TOP(0) Body FROM Notification.Templates; SELECT TOP(0) NextAllowedAt FROM Notification.DispatchLimits; SELECT TOP(0) Envelope FROM Messaging.Outbox; IF NOT EXISTS(SELECT 1 FROM Notification.SchemaVersions WHERE Version=1) THROW 51000,'Notification schema missing',1;", c); await cmd.ExecuteNonQueryAsync(token); return Results.Ok();
    }
    catch { return Results.StatusCode(503); }
});
var api = app.MapGroup("/api/notifications");
api.MapGet("/status", (NotificationSettings settings) => Results.Ok(new { settings.DispatchEnabled, settings.EmailDispatchEnabled, settings.ProviderSupportsIdempotency })).RequireAuthorization("notification.read");
api.MapGet("/preferences", async (HttpContext h, NotificationStore store, CancellationToken token) => Results.Ok(new { data = await store.PreferencesAsync(Actor(h), token) })).RequireAuthorization("notification.read");
api.MapPut("/preferences", async (PreferenceInput input, HttpContext h, NotificationStore store, CancellationToken token) => Results.Ok(new { data = await store.SavePreferencesAsync(Actor(h), input, token) })).RequireAuthorization("notification.read");
api.MapGet("/inbox", async (int? page, HttpContext h, NotificationStore store, CancellationToken token) => Results.Ok(new { data = await store.InboxAsync(Actor(h), page ?? 1, token) })).RequireAuthorization("notification.read");
api.MapPost("/inbox/{id:guid}/read", async (Guid id, HttpContext h, NotificationStore store, CancellationToken token) => { await store.MarkReadAsync(Actor(h), id, token); return Results.NoContent(); }).RequireAuthorization("notification.read");
api.MapGet("/deliveries", async (int? page, HttpContext h, NotificationStore store, CancellationToken token) => Results.Ok(new { data = await store.DeliveriesAsync(Actor(h), page ?? 1, token) })).RequireAuthorization("notification.manage");
api.MapPost("/deliveries/{id:guid}/retry", async (Guid id, RetryInput input, HttpContext h, NotificationStore store, CancellationToken token) => Results.Ok(new { data = await store.RetryAsync(Actor(h), id, input, token) })).RequireAuthorization("notification.manage");
api.MapPost("/deliveries/{id:guid}/resend", async (Guid id, ResendInput input, HttpContext h, NotificationStore store, CancellationToken token) => Results.Ok(new { data = await store.ResendAsync(Actor(h), id, input, token) })).RequireAuthorization("notification.manage");
api.MapGet("/templates", async (HttpContext h, NotificationStore store, CancellationToken token) => Results.Ok(new { data = await store.TemplatesAsync(Actor(h), token) })).RequireAuthorization("notification.templates");
api.MapPut("/templates", async (TemplateInput input, HttpContext h, NotificationStore store, CancellationToken token) => Results.Ok(new { data = await store.SaveTemplateAsync(Actor(h), input, token) })).RequireAuthorization("notification.templates");
app.Run();
static NotificationActor Actor(HttpContext h) => new(Guid.Parse(h.User.FindFirstValue("tenant")!), Guid.Parse(h.User.FindFirstValue("sub")!), h.User.HasClaim("all_stores", "true"), h.User.FindAll("store").Select(v => int.TryParse(v.Value, out var n) ? n : 0).Where(n => n > 0).ToHashSet(), h.User.FindFirstValue("email"), h.User.HasClaim("email_verified", "true"));
public partial class Program;
