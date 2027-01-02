using PizzaERP.Observability;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
namespace PizzaERP.ApiGateway;
public partial class Program
{
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        var extracted = builder.Configuration.GetValue<bool>("Gateway:ExtractedServices");
        if (extracted) builder.Configuration.AddJsonFile("appsettings.Extracted.json", optional: false, reloadOnChange: true).AddEnvironmentVariables();
        builder.AddPizzaTelemetry("pizza-gateway");
        builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 1024 * 1024);
        builder.Services.AddProblemDetails();
        builder.Services.AddReverseProxy().LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
        {
            o.Authority = builder.Configuration["Authentication:Authority"];
            o.MapInboundClaims = false;
            o.RequireHttpsMetadata = !(builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Authentication:AllowHttpDevelopment"));
            o.TokenValidationParameters.ValidAudiences = ["pizza-identity", "pizza-catalog", "pizza-store", "pizza-inventory", "pizza-ordering", "pizza-payment", "pizza-kitchen", "pizza-customer", "pizza-promotion", "pizza-notification", "pizza-reporting"];
            o.TokenValidationParameters.ClockSkew = TimeSpan.FromSeconds(15);
        });
        builder.Services.AddAuthorization(o =>
        {
            o.AddPolicy("catalog", p => p.RequireAuthenticatedUser().RequireClaim("permission", "catalog.read")
                .RequireAssertion(c => c.User.HasClaim("tenant_host", ((HttpContext)c.Resource!).Request.Host.Host.ToLowerInvariant())));
            o.AddPolicy("store", p => p.RequireAuthenticatedUser().RequireAssertion(c =>
                c.User.FindAll("scope").SelectMany(s => s.Value.Split(' ')).Contains("store")
                && c.User.HasClaim("tenant_host", ((HttpContext)c.Resource!).Request.Host.Host.ToLowerInvariant())
                && c.User.FindAll("permission").Any(s => s.Value is "store.read" or "store.write" or "tenant.stores")));
        });
        builder.Services.AddAuthorization(o => o.AddPolicy("inventory", p => p.RequireAuthenticatedUser().RequireAssertion(c =>
            c.User.FindAll("scope").SelectMany(s => s.Value.Split(' ')).Contains("inventory")
            && c.User.HasClaim("tenant_host", ((HttpContext)c.Resource!).Request.Host.Host.ToLowerInvariant())
            && c.User.FindAll("permission").Any(s => s.Value is "inventory.read" or "inventory.write"))));
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy("edge", context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                { PermitLimit = 300, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true }));
        });
        builder.Services.AddAuthorization(o =>
        {
            foreach (var service in new[] { "ordering", "payment", "kitchen", "customer", "promotion", "notification", "reporting" })
            {
                var scope = service;
                o.AddPolicy(scope, p => p.RequireAuthenticatedUser().RequireAssertion(c =>
                    c.User.FindAll("scope").SelectMany(s => s.Value.Split(' ')).Contains(scope)
                    && c.User.HasClaim("tenant_host", ((HttpContext)c.Resource!).Request.Host.Host.ToLowerInvariant().TrimEnd('.'))));
            }
        });
        var app = builder.Build();
        if (builder.Configuration.GetValue<bool>("Gateway:CheckoutExtracted"))
        {
            foreach (var (service, port) in new[] { ("ordering", 5395), ("payment", 5396), ("kitchen", 5397) })
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [$"ReverseProxy:Routes:{service}:ClusterId"] = service,
                    [$"ReverseProxy:Routes:{service}:Order"] = "-20",
                    [$"ReverseProxy:Routes:{service}:Match:Path"] = $"/api/{(service == "payment" ? "payments" : service)}/{{**rest}}",
                    [$"ReverseProxy:Routes:{service}:AuthorizationPolicy"] = service,
                    [$"ReverseProxy:Routes:{service}:Transforms:0:RequestHeaderOriginalHost"] = "true",
                    [$"ReverseProxy:Clusters:{service}:HttpRequest:ActivityTimeout"] = "00:00:05",
                    [$"ReverseProxy:Clusters:{service}:Destinations:primary:Address"] = builder.Configuration[$"Gateway:{char.ToUpperInvariant(service[0]) + service[1..]}Address"] ?? $"http://localhost:{port}/"
                });
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:Routes:payment-ipn:ClusterId"] = "payment",
                ["ReverseProxy:Routes:payment-ipn:Order"] = "-30",
                ["ReverseProxy:Routes:payment-ipn:Match:Path"] = "/api/payments/vnpay/ipn",
                ["ReverseProxy:Routes:payment-ipn:Match:Methods:0"] = "GET",
                ["ReverseProxy:Routes:payment-ipn:Transforms:0:RequestHeaderOriginalHost"] = "true"
            });
        }
        if (builder.Configuration.GetValue<bool>("Gateway:CustomerExtracted"))
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:Routes:customer:ClusterId"] = "customer",
                ["ReverseProxy:Routes:customer:Order"] = "-20",
                ["ReverseProxy:Routes:customer:Match:Path"] = "/api/customers/{**rest}",
                ["ReverseProxy:Routes:customer:AuthorizationPolicy"] = "customer",
                ["ReverseProxy:Routes:customer:Transforms:0:RequestHeaderOriginalHost"] = "true",
                ["ReverseProxy:Clusters:customer:HttpRequest:ActivityTimeout"] = "00:00:05",
                ["ReverseProxy:Clusters:customer:Destinations:primary:Address"] = builder.Configuration["Gateway:CustomerAddress"] ?? "http://localhost:5398/"
            });
        if (builder.Configuration.GetValue<bool>("Gateway:PromotionExtracted"))
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:Routes:promotion:ClusterId"] = "promotion",
                ["ReverseProxy:Routes:promotion:Order"] = "-20",
                ["ReverseProxy:Routes:promotion:Match:Path"] = "/api/promotions/{**rest}",
                ["ReverseProxy:Routes:promotion:AuthorizationPolicy"] = "promotion",
                ["ReverseProxy:Routes:promotion:Transforms:0:RequestHeaderOriginalHost"] = "true",
                ["ReverseProxy:Clusters:promotion:HttpRequest:ActivityTimeout"] = "00:00:05",
                ["ReverseProxy:Clusters:promotion:Destinations:primary:Address"] = builder.Configuration["Gateway:PromotionAddress"] ?? "http://localhost:5399/"
            });
        if (builder.Configuration.GetValue<bool>("Gateway:NotificationExtracted"))
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:Routes:notification:ClusterId"] = "notification",
                ["ReverseProxy:Routes:notification:Order"] = "-20",
                ["ReverseProxy:Routes:notification:Match:Path"] = "/api/notifications/{**rest}",
                ["ReverseProxy:Routes:notification:AuthorizationPolicy"] = "notification",
                ["ReverseProxy:Routes:notification:Transforms:0:RequestHeaderOriginalHost"] = "true",
                ["ReverseProxy:Clusters:notification:HttpRequest:ActivityTimeout"] = "00:00:05",
                ["ReverseProxy:Clusters:notification:Destinations:primary:Address"] = builder.Configuration["Gateway:NotificationAddress"] ?? "http://localhost:5400/"
            });
        if (builder.Configuration.GetValue<bool>("Gateway:ReportingExtracted"))
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:Routes:reporting:ClusterId"] = "reporting",
                ["ReverseProxy:Routes:reporting:Order"] = "-20",
                ["ReverseProxy:Routes:reporting:Match:Path"] = "/api/reportings/{**rest}",
                ["ReverseProxy:Routes:reporting:AuthorizationPolicy"] = "reporting",
                ["ReverseProxy:Routes:reporting:Transforms:0:RequestHeaderOriginalHost"] = "true",
                ["ReverseProxy:Clusters:reporting:HttpRequest:ActivityTimeout"] = "00:00:05",
                ["ReverseProxy:Clusters:reporting:Destinations:primary:Address"] = builder.Configuration["Gateway:ReportingAddress"] ?? "http://localhost:5401/"
            });
        if (builder.Configuration.GetValue<bool>("Gateway:StoreExtracted"))
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:Routes:store:ClusterId"] = "store",
                ["ReverseProxy:Routes:store:Order"] = "-20",
                ["ReverseProxy:Routes:store:Match:Path"] = "/api/stores/{**rest}",
                ["ReverseProxy:Routes:store:AuthorizationPolicy"] = "store",
                ["ReverseProxy:Routes:store:Transforms:0:RequestHeaderOriginalHost"] = "true",
                ["ReverseProxy:Routes:legacy-stores:ClusterId"] = "identity",
                ["ReverseProxy:Routes:legacy-stores:Order"] = "-10",
                ["ReverseProxy:Routes:legacy-stores:Match:Path"] = "/api/tenant/stores/{**rest}",
                ["ReverseProxy:Routes:legacy-stores:Transforms:0:RequestHeaderOriginalHost"] = "true",
                ["ReverseProxy:Clusters:store:HttpRequest:ActivityTimeout"] = "00:00:10",
                ["ReverseProxy:Clusters:store:Destinations:primary:Address"] = builder.Configuration["Gateway:StoreAddress"] ?? "http://localhost:5393/",
                ["ReverseProxy:Clusters:identity:Destinations:primary:Address"] = builder.Configuration["Gateway:IdentityAddress"] ?? builder.Configuration["ReverseProxy:Clusters:identity:Destinations:primary:Address"] ?? "http://localhost:5391/"
            });
        }
        if (builder.Configuration.GetValue<bool>("Gateway:InventoryExtracted"))
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?>
            {
                ["ReverseProxy:Routes:inventory:ClusterId"] = "inventory",
                ["ReverseProxy:Routes:inventory:Order"] = "-20",
                ["ReverseProxy:Routes:inventory:Match:Path"] = "/api/inventory/{**rest}",
                ["ReverseProxy:Routes:inventory:AuthorizationPolicy"] = "inventory",
                ["ReverseProxy:Routes:inventory:Transforms:0:RequestHeaderOriginalHost"] = "true",
                ["ReverseProxy:Clusters:inventory:HttpRequest:ActivityTimeout"] = "00:00:10",
                ["ReverseProxy:Clusters:inventory:Destinations:primary:Address"] = builder.Configuration["Gateway:InventoryAddress"] ?? "http://localhost:5394/"
            });
        }
        app.UseExceptionHandler();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        // Auth and CSRF remain in the legacy API during this migration step.
        app.Use(async (context, next) =>
        {
            if ((context.Request.Path.StartsWithSegments("/api/inventory") && context.Request.Path.Value!.Split('/').Contains("reservations", StringComparer.OrdinalIgnoreCase) && !HttpMethods.IsGet(context.Request.Method))
                || context.Request.Path.StartsWithSegments("/api/internal") || context.Request.Path.StartsWithSegments("/api/dev"))
            { context.Response.StatusCode = 404; return; }
            foreach (var header in new[] { "X-User", "X-User-Id", "X-Tenant", "X-Tenant-Id",
                "X-Forwarded-For", "X-Forwarded-Host", "X-Forwarded-Proto", "X-Forwarded-Prefix", "Forwarded" })
                context.Request.Headers.Remove(header);
            await next(context);
        });
        // Local health intentionally does not depend on a downstream service.
        app.MapGet("/health/live", () => Results.Ok(new { service = "gateway", status = "live" }));
        app.MapGet("/health/ready", () => Results.Ok(new { service = "gateway", status = "ready" }));
        app.MapReverseProxy().RequireRateLimiting("edge");
        app.Run();
    }
}
