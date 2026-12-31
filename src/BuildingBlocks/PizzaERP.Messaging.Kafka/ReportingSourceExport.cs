using System.Data;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
namespace PizzaERP.Messaging.Kafka;

public sealed record ReportingSourcePage(string Source, Guid Epoch, bool HistoryVerified, long Cutoff, long Next,
    bool Complete, DateTimeOffset CapturedAt, IReadOnlyList<IntegrationMessage> Events);

// An owner exports its own durable event log. No Reporting connection can read another owner's SQL database.
public static class ReportingSourceExport
{
    public static RouteHandlerBuilder MapReportingSourceExport(this WebApplication app, string source, string prefix,
        Func<string> connection, IReadOnlySet<string> types,
        Func<ReportingSourcePage, CancellationToken, Task<ReportingSourcePage>>? enrich = null, int take = 100)
    {
        return app.MapGet(prefix + "/reporting/export", async (long? after, long? through, HttpContext h, CancellationToken token) =>
        {
            h.Response.Headers.CacheControl = "no-store";
            if (!Guid.TryParse(h.User.FindFirstValue("tenant"), out var tenant) || tenant == Guid.Empty
                || !Guid.TryParse(h.User.FindFirstValue("sub"), out var actor) || actor == Guid.Empty) return Results.Forbid();
            if (after < 0 || through < 0 || through is { } end && after > end) return Results.BadRequest(new { title = "invalid_source_cursor" });
            var verified = app.Configuration.GetValue<bool>("ReportingExport:HistoryVerified")
                && Guid.TryParse(app.Configuration["ReportingExport:Epoch"], out var epoch) && epoch != Guid.Empty;
            Guid.TryParse(app.Configuration["ReportingExport:Epoch"], out var sourceEpoch);
            try
            {
                var page = await ReadAsync(connection(), source, tenant, sourceEpoch, verified, after ?? 0, through, types, token, take);
                return Results.Ok(new { data = enrich is null ? page : await enrich(page, token) });
            }
            catch (ArgumentException) { return Results.BadRequest(new { title = "invalid_source_cursor" }); }
            catch (Exception e) when (e is SqlException or JsonException or InvalidDataException)
            { return Results.Problem(statusCode: 503, title: "reporting_source_export_unavailable"); }
        }).RequireAuthorization(p => p.RequireAuthenticatedUser().RequireClaim("permission", "reporting.rebuild")
            .RequireClaim("all_stores", "true").RequireAssertion(c =>
            {
                var scopes = c.User.FindAll("scope").SelectMany(s => s.Value.Split(' ')).ToHashSet();
                return scopes.Contains("reporting") && scopes.Contains(source)
                    && c.Resource is HttpContext http && c.User.HasClaim("tenant_host", http.Request.Host.Host.ToLowerInvariant().TrimEnd('.'));
            }));
    }

    public static async Task<ReportingSourcePage> ReadAsync(string connection, string source, Guid tenant, Guid epoch,
        bool historyVerified, long after, long? through, IReadOnlySet<string> types, CancellationToken token, int take = 100)
    {
        if (tenant == Guid.Empty || after < 0 || through < 0 || take is < 1 or > 100 || through is { } end && after > end) throw new ArgumentException("Invalid source cursor");
        await using var c = new SqlConnection(connection); await c.OpenAsync(token);
        // A serializable scan waits for earlier uncommitted inserts before choosing the high watermark.
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var topic = $"pizza.{source}.events.v1"; long high;
        await using (var head = new SqlCommand("SELECT COALESCE(MAX(DeliverySequence),0) FROM Messaging.Outbox WHERE Topic=@topic AND MessageKey LIKE @prefix", c, tx))
        { head.Parameters.AddWithValue("@topic", topic); head.Parameters.AddWithValue("@prefix", tenant.ToString("N") + ":%"); high = Convert.ToInt64(await head.ExecuteScalarAsync(token)); }
        var cutoff = through ?? high; if (cutoff > high || after > cutoff) throw new ArgumentException("Source cursor outside retained history");
        var events = new List<IntegrationMessage>(); var next = after;
        // History verification is an explicit operator assertion after source-ledger reconciliation, never inferred from a nonempty log.
        if (historyVerified && epoch != Guid.Empty)
        {
            await using var cmd = new SqlCommand("SELECT TOP(@take) DeliverySequence,Envelope FROM Messaging.Outbox WHERE Topic=@topic AND MessageKey LIKE @prefix AND DeliverySequence>@after AND DeliverySequence<=@cutoff ORDER BY DeliverySequence", c, tx);
            cmd.Parameters.AddWithValue("@take", take);
            cmd.Parameters.AddWithValue("@topic", topic); cmd.Parameters.AddWithValue("@prefix", tenant.ToString("N") + ":%"); cmd.Parameters.AddWithValue("@after", after); cmd.Parameters.AddWithValue("@cutoff", cutoff);
            await using var r = await cmd.ExecuteReaderAsync(token); var rows = 0;
            while (await r.ReadAsync(token))
            {
                rows++; next = r.GetInt64(0); var m = JsonSerializer.Deserialize<IntegrationMessage>(r.GetString(1), IntegrationMessage.Json) ?? throw new InvalidDataException("Invalid source envelope");
                m.Validate(); if (m.TenantId != tenant) throw new InvalidDataException("Source tenant mismatch");
                if (types.Contains(m.Type)) events.Add(ForReporting(m));
            }
            if (rows < take) next = cutoff;
        }
        await tx.CommitAsync(token);
        return new(source, epoch, historyVerified && epoch != Guid.Empty, cutoff, next, next >= cutoff, DateTimeOffset.UtcNow, events);
    }
    private static IntegrationMessage ForReporting(IntegrationMessage m)
    {
        // The export contract is a projection, not an unrestricted dump of order contacts or provider payloads.
        string[] fields = ["storeId", "attemptId", "amount", "orderAmount", "currency", "cashOnDelivery", "receiptId", "refundId", "entryId", "points", "kind", "referenceId", "grossAmount", "ingredientId", "quantity", "items"];
        var payload = new Dictionary<string, JsonElement>();
        foreach (var name in fields) if (m.Payload.TryGetProperty(name, out var value)) payload[name] = value.Clone();
        if (m.Payload.TryGetProperty("promotion", out var promotion) && promotion.ValueKind == JsonValueKind.Object && promotion.TryGetProperty("discount", out var discount))
            payload["promotion"] = JsonSerializer.SerializeToElement(new { discount = discount.GetDecimal() }, IntegrationMessage.Json);
        return m with { Payload = JsonSerializer.SerializeToElement(payload, IntegrationMessage.Json), TraceParent = null };
    }
}
