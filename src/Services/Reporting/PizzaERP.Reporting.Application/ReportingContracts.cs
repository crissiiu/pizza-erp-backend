using PizzaERP.Reporting.Domain;
using System.Globalization;
using System.Text.Json.Serialization;
namespace PizzaERP.Reporting.Application;

public sealed record ReportingActor(Guid TenantId, Guid ActorId, bool AllStores, IReadOnlySet<int> Stores);
public sealed record ReportingStoreScope(Guid Id, Guid TenantId, int StoreNumber, long Version, string TimeZoneId);
public sealed record StartGeneration(Guid CommandId, Guid? ExpectedActive);
public sealed record SwitchGeneration(Guid CommandId, Guid? ExpectedActive, string Reason);
public sealed record GenerationView(Guid Id, string State, Guid? Previous, Guid ActorId, DateTimeOffset CreatedAt,
    long Version, IReadOnlyList<SourceProgress> Sources);
public sealed record SourceProgress(string Source, Guid? Epoch, long? Cutoff, long Next, bool Complete,
    bool HistoryVerified, DateTimeOffset? CapturedAt, int Facts, int Mismatches, string? Error);
public sealed record ReportRow(DateOnly Day, Guid? StoreId, string Metric, string Unit, string Dimension, [property: JsonIgnore] decimal Total, long Count)
{ [JsonPropertyName("total")] public string ExactTotal => Total.ToString("0.####", CultureInfo.InvariantCulture); }
public sealed record ReportView(Guid GenerationId, string TimeZone, DateOnly From, DateOnly To, int Page,
    IReadOnlyList<ReportRow> Data, IReadOnlyList<SourceProgress> Sources, string Freshness, int? UnreconciledLiveFacts);
public sealed record ReportingSettings(bool Enabled = false, int FreshnessSeconds = 60, string BusinessTimeZone = "UTC");
public sealed class ReportingFault(int status, string code) : Exception(code) { public int Status { get; } = status; }
