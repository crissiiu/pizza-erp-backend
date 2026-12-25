using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using PizzaERP.Infrastructure.Shared;
using PizzaERP.Modules.Identity.Infrastructure.Saas;

namespace PizzaERP.Web.ApiService.Saas;

// Temporary Strangler adapter for legacy-owned Store/sample endpoints. It never
// opens the new Identity database; authorization comes from a bounded-life token.
public static class LegacyTokenSupport
{
    public static void AddLegacyTokens(this IServiceCollection services, IConfiguration config, IHostEnvironment environment)
    {
        services.AddAuthentication(o => { o.DefaultScheme = "legacy-or-oidc"; o.DefaultChallengeScheme = "legacy-or-oidc"; })
            .AddPolicyScheme("legacy-or-oidc", null, o => o.ForwardDefaultSelector = c => c.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? "Bearer" : "Saas")
            .AddJwtBearer("Bearer", o =>
            {
                o.Authority = config["Authentication:Authority"]; o.Audience = "pizza-legacy"; o.MapInboundClaims = false;
                o.RequireHttpsMetadata = !(environment.IsDevelopment() && config.GetValue<bool>("Authentication:AllowHttpDevelopment"));
                o.TokenValidationParameters.AuthenticationType = "Bearer"; o.TokenValidationParameters.ClockSkew = TimeSpan.FromSeconds(15);
                o.Events = new JwtBearerEvents { OnTokenValidated = c =>
                {
                    if (!Guid.TryParse(c.Principal?.FindFirstValue("tenant"), out var tenant) || tenant == Guid.Empty || !c.Principal!.HasClaim("tenant_host", c.HttpContext.Request.Host.Host.ToLowerInvariant()))
                    { c.Fail("Tenant host mismatch."); return Task.CompletedTask; }
                    var placement = config["Legacy:BusinessConnectionName"] ?? "PizzaERP";
                    var resolved = c.HttpContext.RequestServices.GetRequiredService<ResolvedTenant>();
                    resolved.Tenant = new Tenant { Id = tenant, ConnectionName = placement,
                        Slug = c.Principal.FindFirstValue("tenant_slug") ?? "", Name = c.Principal.FindFirstValue("tenant_name") ?? "",
                        FeaturesJson = JsonSerializer.Serialize(c.Principal.FindAll("feature").Select(x => x.Value)),
                        RulesJson = JsonSerializer.Serialize(new { sampleUppercase = c.Principal.HasClaim("sample_uppercase", "true") }) };
                    c.HttpContext.RequestServices.GetRequiredService<TenantContext>().Initialize(tenant, placement);
                    return Task.CompletedTask;
                } };
            });
    }
}
