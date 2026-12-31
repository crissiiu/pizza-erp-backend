using System.Net.Http.Headers;
using System.Net.Http.Json;
using PizzaERP.Notification.Application;
using PizzaERP.Notification.Domain;
namespace PizzaERP.Notification.Infrastructure;

public sealed class NotificationProvider(NotificationStore store, HttpClient client, Uri? endpoint, string? providerToken, bool allowHttpDevelopment = false) : INotificationProvider
{
    public async Task<ProviderResult> SendAsync(DeliveryWork work, CancellationToken token)
    {
        if (work.Channel == "InApp") return await store.DeliverInAppAsync(work, token);
        if (work.Channel != "Email" || endpoint is null || string.IsNullOrWhiteSpace(work.Email)) return new(ProviderDisposition.PermanentFailure, "provider_unconfigured");
        if (!endpoint.IsAbsoluteUri || !string.IsNullOrEmpty(endpoint.UserInfo) || !string.IsNullOrEmpty(endpoint.Query) || endpoint.Scheme != "https" && !(allowHttpDevelopment && endpoint.Scheme == "http" && endpoint.IsLoopback)) return new(ProviderDisposition.PermanentFailure, "provider_requires_tls");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Add("Idempotency-Key", work.Id.ToString("N"));
        if (!string.IsNullOrWhiteSpace(providerToken)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", providerToken);
        request.Content = JsonContent.Create(new { deliveryId = work.Id, tenantId = work.TenantId, recipient = work.Email, subject = work.Subject, text = work.Body });
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.IsSuccessStatusCode) return new(ProviderDisposition.Accepted, "provider_accepted"); // Acceptance is not proof of mailbox delivery.
            if ((int)response.StatusCode == 429) return new(ProviderDisposition.TransientFailure, "provider_rate_limited", (int?)response.Headers.RetryAfter?.Delta?.TotalSeconds);
            if ((int)response.StatusCode is >= 500 or 408 or 409) return new(ProviderDisposition.Unknown, "provider_outcome_unknown");
            return new(ProviderDisposition.PermanentFailure, "provider_rejected");
        }
        catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException && !token.IsCancellationRequested)
        { return new(ProviderDisposition.Unknown, "provider_outcome_unknown"); }
    }
}
