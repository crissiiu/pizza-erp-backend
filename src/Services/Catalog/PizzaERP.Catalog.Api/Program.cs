using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using PizzaERP.Catalog.Application;
using PizzaERP.Catalog.Infrastructure;
using PizzaERP.Infrastructure.Shared;
using PizzaERP.Observability;

var builder = WebApplication.CreateBuilder(args);
builder.AddPizzaTelemetry("pizza-catalog");
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 1048576);
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<CatalogExceptionHandler>();
builder.Services.AddPizzaErpSqlServer();
builder.Services.AddCatalogModule(builder.Configuration);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<IQuoteRepository, QuoteRepository>();
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
{
    o.Authority = builder.Configuration["Authentication:Authority"] ?? throw new InvalidOperationException("Configure Authentication:Authority.");
    o.Audience = "pizza-catalog";
    o.MapInboundClaims = false;
    o.RequireHttpsMetadata = !(builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Authentication:AllowHttpDevelopment"));
    o.TokenValidationParameters = new TokenValidationParameters { ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true, ClockSkew = TimeSpan.FromSeconds(15), NameClaimType = "sub" };
    o.Events = new JwtBearerEvents { OnTokenValidated = context =>
    {
        var host = context.HttpContext.Request.Host.Host.ToLowerInvariant().TrimEnd('.');
        if (!Guid.TryParse(context.Principal?.FindFirstValue("tenant"), out var tenant) || tenant == Guid.Empty ||
            !context.Principal!.HasClaim("tenant_host", host)) context.Fail("Tenant host does not match the signed token.");
        else context.HttpContext.RequestServices.GetRequiredService<TenantContext>().Initialize(tenant, "Catalog");
        return Task.CompletedTask;
    } };
});
builder.Services.AddAuthorization(o =>
{
    foreach (var permission in new[] { "catalog.read", "catalog.write" })
        o.AddPolicy(permission, p => p.RequireAuthenticatedUser().RequireClaim("permission", permission)
            .RequireAssertion(c => c.User.FindAll("scope").SelectMany(s => s.Value.Split(' ')).Contains("catalog")));
});
if (builder.Configuration.GetValue<bool>("Catalog:DispatchEnabled"))
{
    var tenants = builder.Configuration.GetSection("Catalog:DispatchTenants").Get<Guid[]>() ?? [];
    if (tenants.Length == 0 || tenants.Any(t => t == Guid.Empty)) throw new InvalidOperationException("Configure Catalog:DispatchTenants explicitly.");
    builder.Services.AddSingleton(new CatalogDispatchSettings(
        builder.Configuration.GetConnectionString("Catalog") ?? throw new InvalidOperationException("Configure Catalog DB."), tenants));
    builder.Services.AddSingleton<Confluent.Kafka.IProducer<string,string>>(_ => PizzaERP.Messaging.Kafka.KafkaClients.Producer(
        builder.Configuration.GetSection("Kafka").Get<Confluent.Kafka.ProducerConfig>()
        ?? throw new InvalidOperationException("Configure Kafka producer, including BootstrapServers.")));
    builder.Services.AddHostedService<CatalogOutboxDispatcher>();
}
var app = builder.Build();
if (args.Contains("--initialize-catalog"))
{
    await CatalogSchema.InitializeAsync(app.Configuration.GetConnectionString("Catalog") ?? throw new InvalidOperationException("Configure Catalog connection."),
        app.Configuration["Catalog:ExpectedDatabase"] ?? throw new InvalidOperationException("Set Catalog:ExpectedDatabase."),
        Guid.Parse(app.Configuration["Catalog:BootstrapTenant"] ?? throw new InvalidOperationException("Set Catalog:BootstrapTenant.")));
    return;
}
app.UseExceptionHandler();
app.UseAuthentication();
app.UseAuthorization();
app.Use(async (http, next) =>
{
    http.Response.Headers.CacheControl = "no-store";
    if (!app.Configuration.GetValue<bool>("Catalog:WriterEnabled") && http.Request.Path.StartsWithSegments("/api/catalog") && http.Request.Method is not ("GET" or "HEAD" or "OPTIONS"))
    { await Results.Problem(statusCode: 409, title: "catalog_writer_disabled").ExecuteAsync(http); return; }
    await next(http);
});
app.MapGet("/health/live", () => Results.Ok(new { service = "catalog" }));
app.MapGet("/health/ready", async (IConfiguration config, CancellationToken token) =>
{
    try
    {
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(config.GetConnectionString("Catalog"));
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sys.security_policies WHERE name='TenantPolicy' AND is_enabled=1";
        return Convert.ToInt32(await command.ExecuteScalarAsync(token)) == 1 ? Results.Ok() : Results.StatusCode(503);
    }
    catch { return Results.StatusCode(503); }
});
app.MapCatalogProductEndpoints();
app.MapCatalogManagementEndpoints();
app.MapPost("/api/catalog/quotes", async (QuoteRequest input, HttpContext http, IQuoteRepository quotes, CancellationToken token) =>
    ApiNotifications.Success(await quotes.CreateAsync(Guid.Parse(http.User.FindFirstValue("sub")!), input, token)))
    .RequireAuthorization("catalog.read");
app.MapGet("/api/catalog/quotes/{id:guid}", async (Guid id, HttpContext http, IQuoteRepository quotes, CancellationToken token) =>
    await quotes.FindAsync(Guid.Parse(http.User.FindFirstValue("sub")!), id, token) is { } quote ? ApiNotifications.Success(quote) : Results.NotFound())
    .RequireAuthorization("catalog.read");
app.Run();
public partial class Program;
