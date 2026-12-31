using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace PizzaERP.Identity.Api;

public static class OidcBootstrap
{
    public static async Task RegisterClientAsync(IServiceProvider services, IConfiguration config)
    {
        var manager = services.GetRequiredService<IOpenIddictApplicationManager>();
        var descriptor = new OpenIddictApplicationDescriptor
        {
            ClientId = "pizza-bff",
            ClientSecret = config["Oidc:BffSecret"] ?? throw new InvalidOperationException("Configure Oidc:BffSecret in user secrets."),
            ClientType = ClientTypes.Confidential,
            ConsentType = ConsentTypes.Implicit,
            DisplayName = "PizzaERP Next.js BFF"
        };
        foreach (var callback in config.GetSection("Oidc:BffRedirectUris").Get<string[]>() ?? [])
        {
            var uri = new Uri(callback);
            if (uri.Scheme != "https" && !(services.GetRequiredService<IHostEnvironment>().IsDevelopment() && uri.Scheme == "http" && uri.Host.EndsWith(".localhost")))
                throw new InvalidOperationException("BFF callbacks require HTTPS outside .localhost development.");
            if (uri.AbsolutePath != "/api/bff/callback" || !string.IsNullOrEmpty(uri.Query)) throw new InvalidOperationException("Unexpected BFF callback path.");
            descriptor.RedirectUris.Add(uri);
        }
        if (descriptor.RedirectUris.Count == 0) throw new InvalidOperationException("Register exact BFF callback URLs.");
        descriptor.Permissions.UnionWith([
            Permissions.Endpoints.Authorization, Permissions.Endpoints.Token, Permissions.Endpoints.Revocation,
            Permissions.GrantTypes.AuthorizationCode, Permissions.GrantTypes.RefreshToken, Permissions.ResponseTypes.Code,
            Permissions.Scopes.Profile, Permissions.Scopes.Email,
            Permissions.Prefixes.Scope + "catalog", Permissions.Prefixes.Scope + "identity", Permissions.Prefixes.Scope + "store", Permissions.Prefixes.Scope + "inventory",
            Permissions.Prefixes.Scope + "ordering", Permissions.Prefixes.Scope + "payment", Permissions.Prefixes.Scope + "kitchen", Permissions.Prefixes.Scope + "customer", Permissions.Prefixes.Scope + "promotion", Permissions.Prefixes.Scope + "notification", Permissions.Prefixes.Scope + "reporting"
        ]);
        descriptor.Requirements.Add(Requirements.Features.ProofKeyForCodeExchange);
        var existing = await manager.FindByClientIdAsync(descriptor.ClientId);
        if (existing is null) await manager.CreateAsync(descriptor); else await manager.UpdateAsync(existing, descriptor);
    }
}
