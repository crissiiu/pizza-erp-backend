using System.Text.Json;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Reporting.Domain;
namespace PizzaERP.Reporting.Infrastructure;

public static class FactNormalizer
{
    public static readonly string[] Sources = ["ordering", "payment", "inventory", "customer", "promotion"];
    public static readonly IReadOnlyDictionary<string, string[]> Types = new Dictionary<string, string[]>
    {
        ["ordering"] = ["OrderConfirmed", "OrderReady", "OrderOutForDelivery", "OrderCompleted", "OrderCancelled"],
        ["payment"] = ["PaymentCodRegistered", "PaymentCodRejected", "PaymentCodCancelled", "PaymentCodCancelRejected", "PaymentCodCollected", "PaymentCodRefunded", "PaymentAuthorized", "PaymentFailed", "PaymentUnknown", "PaymentCaptured", "PaymentCapturedLate", "RefundCompleted", "PaymentRefunded.v1"],
        ["inventory"] = ["InventoryReceived.v1", "InventoryReserved", "InventoryRejected", "InventoryCommitted", "InventoryReleased", "InventoryExpired"],
        ["customer"] = ["LoyaltyChanged.v1"],
        ["promotion"] = ["PromotionReserved", "PromotionRejected", "PromotionConfirmed", "PromotionConfirmRejected", "PromotionReleased", "PromotionReleaseRejected", "PromotionExpired"]
    };
    public static IReadOnlyList<ReportFact> Normalize(string source, IntegrationMessage m)
    {
        m.Validate(); if (!Types.TryGetValue(source, out var known) || !known.Contains(m.Type)) throw new InvalidDataException("Unknown reporting source/type");
        if (m.OccurredAtUtc > DateTimeOffset.UtcNow.AddMinutes(5)) throw new InvalidDataException("Future reporting fact");
        var p = m.Payload; var result = new List<ReportFact>();
        Guid Id(string name) => p.TryGetProperty(name, out var value) && value.TryGetGuid(out var id) && id != Guid.Empty ? id : throw new InvalidDataException("Invalid reporting reference");
        Guid Store() => Id("storeId");
        Guid? PaymentStore() => p.TryGetProperty("storeId", out _) ? Store() : null; // Older online facts resolve through the local Ordering projection.
        decimal Money(string name = "amount")
        {
            if (!p.TryGetProperty(name, out var value) || !value.TryGetDecimal(out var amount) || amount <= 0 || amount > 999999999999999999m || decimal.Round(amount, 4) != amount) throw new InvalidDataException("Invalid reporting amount");
            return amount;
        }
        string Currency()
        { var v = p.GetProperty("currency").GetString(); if (v is null || v.Length != 3 || v.Any(c => c is < 'A' or > 'Z')) throw new InvalidDataException("Invalid currency"); return v; }
        void Add(string key, string metric, string unit, decimal value, Guid? store, string dimension = "")
            => result.Add(new(key, metric, unit, value, store, m.AggregateId, dimension, m.OccurredAtUtc.ToUniversalTime()));
        switch (source)
        {
            case "ordering":
                Add($"{m.Type}:{m.AggregateId:N}", m.Type switch { "OrderConfirmed" => "orders_confirmed", "OrderReady" => "orders_ready", "OrderOutForDelivery" => "orders_out_for_delivery", "OrderCompleted" => "orders_completed", _ => "orders_cancelled" }, "COUNT", 1, Store());
                if (m.Type == "OrderCompleted" && p.GetProperty("cashOnDelivery").GetBoolean()) Add($"cod_due:{m.AggregateId:N}", "cod_due", Currency(), Money(), Store());
                break;
            case "payment":
                if (m.Type is "PaymentCaptured" or "PaymentCapturedLate" or "PaymentCodCollected")
                    Add($"capture:{Id("attemptId"):N}", m.Type == "PaymentCodCollected" ? "cash_collected" : "online_captured", Currency(), Money(), m.Type == "PaymentCodCollected" ? Store() : PaymentStore());
                else if (m.Type is "PaymentCodRefunded" or "RefundCompleted" or "PaymentRefunded.v1")
                {
                    var reference = m.Type == "PaymentCodRefunded" ? Id("receiptId") : m.Type == "PaymentRefunded.v1" ? Id("refundId") : Id("attemptId");
                    Add($"refund:{reference:N}", "refunded", Currency(), Money(), m.Type == "PaymentCodRefunded" ? Store() : PaymentStore());
                }
                break;
            case "inventory":
                if (m.Type == "InventoryReceived.v1") Add($"receipt:{m.AggregateId:N}", "stock_received", "QTY", Money("quantity"), Store(), Id("ingredientId").ToString("N"));
                else if (m.Type == "InventoryCommitted")
                {
                    if (!p.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() is < 1 or > 1000) throw new InvalidDataException("Inventory history requires item quantities");
                    var ids = new HashSet<Guid>();
                    foreach (var item in items.EnumerateArray())
                    {
                        var ingredient = item.GetProperty("ingredientId").GetGuid(); var qty = item.GetProperty("quantity").GetDecimal();
                        if (ingredient == Guid.Empty || !ids.Add(ingredient) || qty <= 0 || qty > 99999999999999m || decimal.Round(qty, 4) != qty) throw new InvalidDataException("Invalid reporting inventory item");
                        Add($"consumed:{m.AggregateId:N}:{ingredient:N}", "stock_consumed", "QTY", qty, Store(), ingredient.ToString("N"));
                    }
                }
                break;
            case "customer":
                var points = p.GetProperty("points").GetInt64(); var kind = p.GetProperty("kind").GetString();
                if (points == 0 || kind is not ("Earn" or "Reversal" or "Spend" or "Adjustment")) throw new InvalidDataException("Invalid reporting loyalty entry");
                Add($"loyalty:{Id("entryId"):N}", "loyalty_" + kind.ToLowerInvariant(), "POINTS", points, null);
                break;
            case "promotion":
                if (m.Type is "PromotionConfirmed" or "PromotionReserved" or "PromotionReleased" or "PromotionExpired")
                {
                    Add($"{m.Type}:{m.AggregateId:N}", m.Type switch { "PromotionConfirmed" => "vouchers_redeemed", "PromotionReserved" => "vouchers_reserved", "PromotionReleased" => "vouchers_released", _ => "vouchers_expired" }, "COUNT", 1, Store());
                    if (m.Type == "PromotionConfirmed")
                    {
                        var discount = p.GetProperty("promotion").GetProperty("discount").GetDecimal();
                        if (discount <= 0 || discount >= Money("grossAmount")) throw new InvalidDataException("Invalid promotion discount");
                        Add($"discount:{m.AggregateId:N}", "promotion_discount", Currency(), discount, Store());
                    }
                }
                break;
        }
        return result;
    }
}
