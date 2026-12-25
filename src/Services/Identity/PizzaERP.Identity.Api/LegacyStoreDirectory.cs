using System.Net.Http.Headers;
using System.Text.Json;
using PizzaERP.Identity.Infrastructure.Saas;

namespace PizzaERP.Identity.Api;

// Compatibility adapter. Cutover is explicit; no cross-owner database reads or dual writes.
public sealed class LegacyStoreDirectory(HttpClient client, IHttpContextAccessor accessor, IConfiguration configuration)
{
    public sealed record Store(int StoreId, string StoreCode, string StoreName);
    private HttpRequestMessage Request(HttpMethod method, object? body = null)
    {
        var http = accessor.HttpContext ?? throw new InvalidOperationException();
        var bearer = http.Request.Headers.Authorization.ToString();
        if (!bearer.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) throw new SaasApiException(401, "oidc_required", "Use the OIDC BFF session for legacy store operations.");
        var extracted = configuration["Store:DirectoryMode"] == "extracted";
        var request = new HttpRequestMessage(method, extracted ? "/api/stores/directory" : "/api/tenant/stores");
        request.Headers.Authorization = AuthenticationHeaderValue.Parse(bearer);
        request.Headers.Host = http.Request.Host.Value;
        if (body is not null) request.Content = JsonContent.Create(body);
        return request;
    }
    public async Task<Store[]> ListAsync(CancellationToken token)
    {
        using var request = Request(HttpMethod.Get);
        using var response = await client.SendAsync(request, token);
        if (!response.IsSuccessStatusCode) throw new SaasApiException((int)response.StatusCode, "store_directory_unavailable", "Cannot verify store scope.");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        return document.RootElement.GetProperty("data").Deserialize<Store[]>(new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [];
    }
    public async Task ValidateAsync(int[] ids, CancellationToken token)
    {
        if (ids is null || ids.Length > 100 || ids.Any(id => id < 1)) throw new SaasApiException(400, "invalid_stores", "Invalid store scope.");
        if (ids.Length == 0) return;
        var known = (await ListAsync(token)).Select(s => s.StoreId).ToHashSet();
        if (ids.Any(id => !known.Contains(id))) throw new SaasApiException(400, "invalid_stores", "Store does not belong to this tenant.");
    }
    public async Task<IResult> CreateAsync(object input, CancellationToken token)
    {
        if (configuration["Store:DirectoryMode"] == "extracted")
            throw new SaasApiException(409, "use_store_api", "Create branches with timezone and hours through POST /api/stores after Store cutover.");
        using var request = Request(HttpMethod.Post, input);
        using var response = await client.SendAsync(request, token);
        return Results.Content(await response.Content.ReadAsStringAsync(token), "application/json", statusCode: (int)response.StatusCode);
    }
}
