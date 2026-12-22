using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using PizzaERP.Modules.Identity.Infrastructure.Saas;

namespace PizzaERP.Web.ApiService.Saas;

public static class SaasBootstrap
{
    // Explicit CLI only; never create/alter an existing business database on API startup.
    public static async Task<bool> RunAsync(IServiceProvider services, IConfiguration config, string[] args)
    {
        if (!args.Contains("--initialize-control") && !args.Contains("--bootstrap-admin")) return false;
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SaasDbContext>();
        if (args.Contains("--initialize-control"))
        {
            var connection = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(config.GetConnectionString("SaasControl"));
            var business = config.GetSection("Saas:AllowedConnections").Get<string[]>() ?? ["PizzaERP"];
            if (business.Select(config.GetConnectionString).Where(x => x is not null).Select(x => new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(x)).Any(x => x.DataSource.Equals(connection.DataSource, StringComparison.OrdinalIgnoreCase) && x.InitialCatalog.Equals(connection.InitialCatalog, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Control DB must be separate from every business DB.");
            await db.Database.EnsureCreatedAsync();
            // If an existing unrelated DB was supplied EnsureCreated won't create tables; fail visibly.
            await db.Tenants.CountAsync();
            Console.WriteLine("Control schema v1 initialized. No business migration was run.");
        }
        if (args.Contains("--bootstrap-admin"))
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<SaasUser>>();
            var email = config["Bootstrap:Email"] ?? throw new InvalidOperationException("Set Bootstrap__Email.");
            var password = config["Bootstrap:Password"] ?? throw new InvalidOperationException("Set Bootstrap__Password.");
            if (await db.Users.AnyAsync(x => x.IsPlatformAdmin)) throw new InvalidOperationException("A platform administrator already exists; bootstrap is one-time only.");
            var user = new SaasUser { Id = Guid.NewGuid(), Email = email, UserName = email, EmailConfirmed = true, IsPlatformAdmin = true };
            AuthEndpoints.IdentityCheck(await users.CreateAsync(user, password));
            Console.WriteLine("Platform administrator created. Complete TOTP enrollment on platform host.");
        }
        return true;
    }
}
