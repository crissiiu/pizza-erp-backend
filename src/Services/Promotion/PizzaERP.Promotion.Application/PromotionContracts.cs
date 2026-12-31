using PizzaERP.Promotion.Domain;
namespace PizzaERP.Promotion.Application;

public sealed record PromotionActor(Guid TenantId, Guid ActorId, bool AllStores, IReadOnlySet<int> Stores);
public sealed record CampaignSave(Guid CommandId, int ExpectedVersion, CampaignDefinition Definition);
public sealed record CampaignView(Guid Id, int Version, CampaignDefinition Definition, int Held, int Redeemed);
public sealed record PromotionSettings(bool Enabled = false);
public sealed record PromotionOffer(Guid CampaignId, string Code, int Version, decimal Discount);
public sealed record PromotionPreview(Guid QuoteId, Guid StoreId, Guid CustomerId, string Code);
public sealed record PromotionPreviewResult(PromotionOffer Offer, decimal GrossAmount, decimal Total,
    string Currency, DateTimeOffset ExpiresAt);
public sealed record PromotionStoreScope(Guid StoreId, int StoreNumber, bool IsOpen);
public sealed class PromotionFault(int status, string code) : Exception(code) { public int Status { get; } = status; }
