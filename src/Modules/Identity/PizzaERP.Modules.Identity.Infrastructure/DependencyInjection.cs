using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using PizzaERP.Modules.Identity.Infrastructure.Saas;

namespace PizzaERP.Modules.Identity.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddIdentityModule(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<SaasDbContext>(options => options.UseSqlServer(configuration.GetConnectionString("SaasControl")
            ?? throw new InvalidOperationException("ConnectionStrings:SaasControl must point to a separate control database.")));
        services.AddIdentityCore<SaasUser>(o =>
        {
            o.User.RequireUniqueEmail = true;
            o.Password.RequiredLength = 12;
            o.Lockout.MaxFailedAccessAttempts = 5;
            o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        }).AddEntityFrameworkStores<SaasDbContext>().AddDefaultTokenProviders();
        services.Configure<DataProtectionTokenProviderOptions>(o => o.TokenLifespan = TimeSpan.FromHours(1));
        services.AddAuthentication("Saas").AddCookie("Saas", o =>
        {
            o.Cookie.Name = "pizza.session";
            o.Cookie.HttpOnly = true;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.SecurePolicy = configuration.GetValue<bool>("Saas:AllowHttpDevelopment") ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
            o.ExpireTimeSpan = TimeSpan.FromHours(8);
            o.SlidingExpiration = false;
            o.EventsType = typeof(SessionCookieEvents);
        });
        services.AddAntiforgery(o => { o.HeaderName = "X-CSRF-TOKEN"; o.Cookie.Name = "pizza.csrf"; o.Cookie.SameSite = SameSiteMode.Strict; });
        services.AddScoped<ResolvedTenant>();
        services.AddScoped<SessionCookieEvents>();
        services.AddScoped<SessionService>();
        services.AddHostedService<AccountMailSender>();
        services.AddScoped<IAuthorizationHandler, TenantPermissionHandler>();
        services.AddAuthorization(o =>
        {
            foreach (var permission in SaasPermissions.All.Append("platform"))
                o.AddPolicy(permission, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(permission)));
        });
        return services;
    }
}
