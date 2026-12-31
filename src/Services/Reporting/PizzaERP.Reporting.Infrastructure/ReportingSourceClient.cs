using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Reporting.Application;
namespace PizzaERP.Reporting.Infrastructure;
public static class ReportingSourceClient
{
    public static async Task<IReadOnlyList<ReportingStoreScope>> StoreScopesAsync(HttpClient client, string address,
        string bearer, string tenantHost, bool allowHttpDevelopment, CancellationToken token)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var origin) || !string.IsNullOrEmpty(origin.UserInfo) || !string.IsNullOrEmpty(origin.Query) || !string.IsNullOrEmpty(origin.Fragment)
            || origin.Scheme != "https" && !(allowHttpDevelopment && origin.Scheme == "http" && origin.IsLoopback)) throw new ReportingFault(503, "reporting_store_address_invalid");
        using var request = new HttpRequestMessage(HttpMethod.Get, address.TrimEnd('/') + "/api/stores/"); request.Headers.TryAddWithoutValidation("Authorization", bearer); request.Headers.Host = tenantHost;
        using var response = await client.SendAsync(request, token);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized) throw new ReportingFault(409, "store_read_scope_and_audience_required");
        if (!response.IsSuccessStatusCode) throw new ReportingFault(503, "reporting_store_snapshot_unavailable");
        var root = await response.Content.ReadFromJsonAsync<JsonElement>(IntegrationMessage.Json, token); var items = root.GetProperty("data");
        if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > 5000) throw new ReportingFault(422, "store_scope_snapshot_too_large");
        return items.EnumerateArray().Select(s => new ReportingStoreScope(s.GetProperty("id").GetGuid(), s.GetProperty("tenantId").GetGuid(), s.GetProperty("storeNumber").GetInt32(), s.GetProperty("version").GetInt64(), s.GetProperty("definition").GetProperty("timeZoneId").GetString()!)).ToArray();
    }
    public static readonly IReadOnlyDictionary<string, string> Paths = new Dictionary<string, string>
    { ["ordering"] = "/api/ordering/orders", ["payment"] = "/api/payments", ["inventory"] = "/api/inventory", ["customer"] = "/api/customers", ["promotion"] = "/api/promotions" };
    private sealed record Response(ReportingSourcePage Data);
    public static async Task<ReportingSourcePage> PullAsync(HttpClient client, string address, string source, SourceProgress progress,
        string bearer, string tenantHost, bool allowHttpDevelopment, CancellationToken token)
    {
        if (!Paths.ContainsKey(source) || !Uri.TryCreate(address, UriKind.Absolute, out var origin) || !string.IsNullOrEmpty(origin.UserInfo)
            || !string.IsNullOrEmpty(origin.Query) || !string.IsNullOrEmpty(origin.Fragment) || origin.Scheme != "https" && !(allowHttpDevelopment && origin.Scheme == "http" && origin.IsLoopback)) throw new ReportingFault(503, "reporting_source_address_invalid");
        var url = address.TrimEnd('/') + Paths[source] + "/reporting/export?after=" + progress.Next + (progress.Cutoff is { } end ? "&through=" + end : "");
        using var request = new HttpRequestMessage(HttpMethod.Get, url); request.Headers.TryAddWithoutValidation("Authorization", bearer); request.Headers.Host = tenantHost;
        using var response = await client.SendAsync(request, token);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized) throw new ReportingFault(409, "reporting_source_authorization_required");
        if (!response.IsSuccessStatusCode) throw new ReportingFault(503, "reporting_source_unavailable");
        var result = await response.Content.ReadFromJsonAsync<Response>(IntegrationMessage.Json, token);
        if (result?.Data is not { } data || data.Source != source) throw new ReportingFault(409, "reporting_source_response_mismatch");
        return data;
    }
}
