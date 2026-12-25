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
            o.TokenValidationParameters.ValidAudiences = ["pizza-identity", "pizza-catalog"];
            o.TokenValidationParameters.ClockSkew = TimeSpan.FromSeconds(15);
        });
        builder.Services.AddAuthorization(o => o.AddPolicy("catalog", p => p.RequireAuthenticatedUser().RequireClaim("permission", "catalog.read")
            .RequireAssertion(c => c.User.HasClaim("tenant_host", ((HttpContext)c.Resource!).Request.Host.Host.ToLowerInvariant()))));
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy("edge", context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                { PermitLimit = 300, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true }));
        });
        var app = builder.Build();
        app.UseExceptionHandler();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        // Auth and CSRF remain in the legacy API during this migration step.
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/api/internal") || context.Request.Path.StartsWithSegments("/api/dev"))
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
