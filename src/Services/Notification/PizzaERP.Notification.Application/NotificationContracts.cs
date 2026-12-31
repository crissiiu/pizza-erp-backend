using PizzaERP.Notification.Domain;
namespace PizzaERP.Notification.Application;

public sealed record NotificationActor(Guid TenantId, Guid ActorId, bool AllStores, IReadOnlySet<int> Stores,
    string? Email = null, bool EmailVerified = false);
public sealed record PreferenceInput(bool InApp, bool Email, long ExpectedVersion);
public sealed record PreferenceView(bool InApp, bool Email, long Version, string? MaskedEmail, bool EmailVerified);
public sealed record NotificationSettings(bool DispatchEnabled = true, bool EmailDispatchEnabled = false,
    bool ProviderSupportsIdempotency = false, int MaximumAttempts = 5, int DeliveryTtlMinutes = 1440,
    int LeaseSeconds = 45, int RetentionDays = 30, int TenantIntervalMilliseconds = 200, int ProviderIntervalMilliseconds = 50);
public sealed record TemplateInput(string Kind, int ExpectedVersion, string Subject, string Body);
public sealed record TemplateView(string Kind, int Version, string Subject, string Body);
public sealed record RetryInput(Guid CommandId, string Reason);
public sealed record ResendInput(Guid CommandId, string Reason, bool AcknowledgePossibleDuplicate = false);
public sealed record InboxNotification(Guid Id, Guid OrderId, string Kind, string Subject, string Body,
    DateTimeOffset DeliveredAt, DateTimeOffset? ReadAt);
public sealed record DeliveryView(Guid Id, Guid OrderId, Guid StoreId, Guid ActorId, string Kind,
    string Channel, string State, int TemplateVersion, int Attempts, DateTimeOffset CreatedAt,
    DateTimeOffset Deadline, DateTimeOffset? NextAttempt, string? LastCode, long Version);
public sealed record DeliveryWork(Guid Id, Guid TenantId, Guid ActorId, Guid OrderId, string Kind,
    string Channel, string Subject, string Body, string? Email, Guid LeaseId, int Attempt);
public sealed record ProviderResult(ProviderDisposition Disposition, string Code, int? RetryAfterSeconds = null);
public interface INotificationProvider
{
    Task<ProviderResult> SendAsync(DeliveryWork work, CancellationToken token);
}
public interface IRecipientProtector
{
    string Protect(Guid tenant, Guid actor, string email);
    string Unprotect(Guid tenant, Guid actor, string value);
}
public sealed class NotificationFault(int status, string code) : Exception(code) { public int Status { get; } = status; }
