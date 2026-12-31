namespace PizzaERP.Ordering.Domain;

public sealed record CheckoutLine(int ProductId, int VariantId, string Name, int Quantity,
    decimal UnitPrice, Guid RecipeVersion);

// Consumer-owned Catalog snapshot. No reference to Catalog's implementation or database.
public sealed record CheckoutQuote(Guid Id, Guid TenantId, Guid ActorId, DateTimeOffset ExpiresAt,
    string Currency, decimal Total, CheckoutLine[] Lines)
{
    public void Validate(Guid tenant, Guid actor, DateTimeOffset now)
    {
        if (Id == Guid.Empty || TenantId != tenant || ActorId != actor || ExpiresAt <= now
            || Currency != "VND" || Total <= 0 || Total > 999999999999999999m || decimal.Truncate(Total) != Total
            || Lines is not { Length: > 0 and <= 100 }
            || Lines.Any(l => l is null || l.ProductId < 1 || l.VariantId < 1
                || string.IsNullOrWhiteSpace(l.Name) || l.Quantity is < 1 or > 100
                || l.UnitPrice < 0 || decimal.Truncate(l.UnitPrice) != l.UnitPrice || l.RecipeVersion == Guid.Empty)
            || Lines.Select(l => l.VariantId).Distinct().Count() != Lines.Length
            || Lines.Sum(l => checked(l.UnitPrice * l.Quantity)) != Total)
            throw new ArgumentException("Invalid or expired server quote.");
    }
}

public enum CheckoutPhase { Reserving, AcceptingKitchen, AwaitingPayment, Committing, Confirmed,
    Preparing, Ready, Completed, Compensating, RefundPending, Cancelled, ManualReview, OutForDelivery,
    ReservingPromotion, ConfirmingPromotion }
public sealed record DeliveryDetails(string RecipientName, string Phone, string Address);
// Consumer-owned consent fields. Promotion computes and verifies the actual discount.
public sealed record CheckoutPromotion(Guid CampaignId, string Code, int Version, decimal Discount);
public enum ResourceState { Unknown, Held, Committed, Released, Rejected }

// This record is the durable state, not a request DTO. Only trusted application code may restore it.
public sealed record CheckoutProcess(Guid Id, Guid TenantId, Guid ActorId, Guid StoreId,
    CheckoutQuote Quote, DateTimeOffset Deadline, Guid AttemptId, bool CashOnDelivery = false)
{
    public CheckoutPhase Phase { get; init; } = CheckoutPhase.Reserving;
    public long Version { get; init; } = 1;
    public ResourceState Inventory { get; init; }
    public ResourceState Kitchen { get; init; }
    public bool Paid { get; init; }
    public bool Refunded { get; init; }
    public bool PaymentRequested { get; init; }
    public bool KitchenRequested { get; init; }
    public bool PaymentResolved { get; init; }
    public bool CodRequested { get; init; }
    public bool CodRegistered { get; init; }
    public bool CodCancelled { get; init; }
    public string? Fulfillment { get; init; }
    public DeliveryDetails? Delivery { get; init; }
    public Guid? CustomerId { get; init; }
    public CheckoutPromotion? Promotion { get; init; }
    public ResourceState PromotionState { get; init; }
    public decimal PromotionDiscount { get; init; }
    public DateTimeOffset? PromotionExpiresAt { get; init; }
    public bool InventoryRequested { get; init; } = true; // Missing in older persisted checkouts.
    public decimal PayableTotal => Quote.Total - PromotionDiscount;

    public (CheckoutProcess State, string[] Commands) Apply(string fact, DateTimeOffset now)
    {
        var s = this;
        var commands = new List<string>();
        var terminal = Phase is CheckoutPhase.Cancelled or CheckoutPhase.Compensating
            or CheckoutPhase.RefundPending or CheckoutPhase.ManualReview;
        var expired = now >= Deadline || PromotionState == ResourceState.Held && PromotionExpiresAt is { } promotionExpiry && now >= promotionExpiry;

        // Record external effects even after cancellation/deadline. Never drop money already collected.
        switch (fact)
        {
            case "PromotionReserved" when Promotion is not null:
                if (PromotionState != ResourceState.Unknown) return (this, []);
                if (Promotion.Discount <= 0 || Promotion.Discount >= Quote.Total || Promotion.Discount != decimal.Truncate(Promotion.Discount))
                    throw new InvalidOperationException("Invalid promotion consent.");
                s = s with { PromotionState = ResourceState.Held, PromotionDiscount = Promotion.Discount };
                if (terminal || expired || PromotionExpiresAt is { } holdUntil && now >= holdUntil) return Compensate(s, commands);
                if (Phase != CheckoutPhase.ReservingPromotion) throw new InvalidOperationException("Unexpected promotion reservation.");
                s = s with { Phase = CheckoutPhase.Reserving, InventoryRequested = true }; commands.Add("ReserveInventory.v1"); break;
            case "PromotionRejected" when Promotion is not null:
                if (PromotionState != ResourceState.Unknown) return (this, []);
                return Compensate(s with { PromotionState = ResourceState.Rejected }, commands);
            case "PromotionConfirmed" when Promotion is not null:
                if (PromotionState == ResourceState.Committed) return (this, []);
                s = s with { PromotionState = ResourceState.Committed };
                if (terminal || expired || Phase != CheckoutPhase.ConfirmingPromotion || Inventory != ResourceState.Committed)
                    return Compensate(s with { Phase = CheckoutPhase.ManualReview }, commands);
                s = s with { Phase = CheckoutPhase.Confirmed }; commands.Add("StartKitchenPreparation.v1"); commands.Add("OrderConfirmed"); break;
            case "PromotionReleased" when Promotion is not null:
            case "PromotionExpired" when Promotion is not null:
            case "PromotionConfirmRejected" when Promotion is not null:
                if (PromotionState is ResourceState.Committed or ResourceState.Released or ResourceState.Rejected || Phase is CheckoutPhase.Preparing or CheckoutPhase.Ready or CheckoutPhase.Completed or CheckoutPhase.OutForDelivery) return (this, []);
                return Compensate(s with { PromotionState = ResourceState.Released }, commands);
            case "PromotionReleaseRejected" when Promotion is not null:
                return (s with { Phase = CheckoutPhase.ManualReview, Version = Version + 1 }, []);
            case "PaymentCaptured":
            case "PaymentCapturedLate":
                if (CashOnDelivery || Paid) return (this, []);
                s = s with { Paid = true, PaymentResolved = true };
                if (terminal || expired || fact == "PaymentCapturedLate")
                    return Compensate(s, commands);
                if (Phase != CheckoutPhase.AwaitingPayment)
                    return Compensate(s with { Phase = CheckoutPhase.ManualReview }, commands);
                s = s with { Phase = CheckoutPhase.Committing };
                commands.Add("CommitInventory.v1");
                break;
            case "InventoryReserved":
                if (Inventory != ResourceState.Unknown) return (this, []);
                s = s with { Inventory = ResourceState.Held };
                if (terminal || expired) return Compensate(s, commands);
                s = s with { Phase = CheckoutPhase.AcceptingKitchen, KitchenRequested = true };
                commands.Add("RequestKitchenAcceptance.v1");
                break;
            case "InventoryRejected":
                if (Inventory != ResourceState.Unknown) return (this, []);
                return Compensate(s with { Inventory = ResourceState.Rejected }, commands);
            case "KitchenAccepted":
                if (Kitchen != ResourceState.Unknown) return (this, []);
                s = s with { Kitchen = ResourceState.Held };
                if (terminal || expired) return Compensate(s, commands);
                if (Phase != CheckoutPhase.AcceptingKitchen) throw new InvalidOperationException("Unexpected Kitchen acceptance.");
                s = s with { Phase = CheckoutPhase.AwaitingPayment,
                    PaymentRequested = !CashOnDelivery, CodRequested = CashOnDelivery };
                commands.Add(CashOnDelivery ? "RegisterCodPayment.v1" : "RequestPayment.v1");
                break;
            case "PaymentCodRegistered" when CashOnDelivery && CodRequested:
                if (CodRegistered) return (this, []);
                s = s with { CodRegistered = true };
                if (terminal || expired) return Compensate(s, commands);
                if (Phase != CheckoutPhase.AwaitingPayment) throw new InvalidOperationException("Unexpected COD registration.");
                s = s with { Phase = CheckoutPhase.Committing }; commands.Add("CommitInventory.v1"); break;
            case "PaymentCodRejected" when CashOnDelivery && CodRequested:
            case "PaymentCodCancelled" when CashOnDelivery && CodRequested:
                if (CodCancelled) return (this, []);
                return Compensate(s with { CodCancelled = true }, commands);
            case "PaymentCodCancelRejected" when CashOnDelivery && CodRequested:
                return (s with { Phase = CheckoutPhase.ManualReview, Version = Version + 1 }, []);
            case "KitchenRejected":
                if (Kitchen != ResourceState.Unknown) return (this, []);
                return Compensate(s with { Kitchen = ResourceState.Rejected }, commands);
            case "KitchenExpired":
            case "KitchenStartRejected":
                if (Phase is CheckoutPhase.Preparing or CheckoutPhase.Ready or CheckoutPhase.Completed or CheckoutPhase.OutForDelivery) return (this, []);
                return Compensate(s with { Kitchen = ResourceState.Released }, commands);
            case "KitchenCancelRejected":
                return (s with { Phase = CheckoutPhase.ManualReview, Version = Version + 1 }, []);
            case "InventoryCommitted":
                if (Inventory == ResourceState.Committed) return (this, []);
                s = s with { Inventory = ResourceState.Committed };
                if (terminal || expired || Phase != CheckoutPhase.Committing)
                    return Compensate(s with { Phase = CheckoutPhase.ManualReview }, commands);
                if (Promotion is not null)
                { s = s with { Phase = CheckoutPhase.ConfirmingPromotion }; commands.Add("ConfirmPromotion.v1"); }
                else
                { s = s with { Phase = CheckoutPhase.Confirmed }; commands.Add("StartKitchenPreparation.v1"); commands.Add("OrderConfirmed"); }
                break;
            case "InventoryExpired":
            case "InventoryReleased":
                if (Inventory is ResourceState.Committed or ResourceState.Released) return (this, []);
                return Compensate(s with { Inventory = ResourceState.Released }, commands);
            case "KitchenCancelled":
                if (Kitchen == ResourceState.Released) return (this, []);
                return Compensate(s with { Kitchen = ResourceState.Released }, commands);
            case "PaymentFailed":
                if (Paid || PaymentResolved) return (this, []);
                return Compensate(s with { PaymentResolved = true }, commands);
            case "PaymentUnknown" when PaymentRequested && !PaymentResolved && !terminal:
                commands.Add("ReconcilePayment.v1"); break;
            case "RefundCompleted":
                if (!Paid || Refunded) return (this, []);
                return Compensate(s with { Refunded = true }, commands);
            case "KitchenStarted" when Phase == CheckoutPhase.Confirmed:
                s = s with { Phase = CheckoutPhase.Preparing }; break;
            case "KitchenReady" when Phase == CheckoutPhase.Preparing:
                s = s with { Phase = CheckoutPhase.Ready }; commands.Add("OrderReady"); break;
            case "HandedOver" when Phase == CheckoutPhase.Ready:
                s = s with { Phase = Fulfillment == "delivery" ? CheckoutPhase.OutForDelivery : CheckoutPhase.Completed };
                commands.Add(Fulfillment == "delivery" ? "OrderOutForDelivery" : "OrderCompleted"); break;
            case "DeliveryConfirmed" when Phase == CheckoutPhase.OutForDelivery:
                s = s with { Phase = CheckoutPhase.Completed }; commands.Add("OrderCompleted"); break;
            case "Cancel":
                if (Phase is CheckoutPhase.Confirmed or CheckoutPhase.Preparing or CheckoutPhase.Ready or CheckoutPhase.Completed or CheckoutPhase.OutForDelivery or CheckoutPhase.ConfirmingPromotion)
                    throw new InvalidOperationException("Confirmed orders require a separate waste/refund policy.");
                if (terminal) return (this, []);
                return Compensate(s, commands);
            case "Deadline" when now >= Deadline.AddMinutes(5)
                && Phase is CheckoutPhase.Compensating or CheckoutPhase.RefundPending:
                return (s with { Phase = CheckoutPhase.ManualReview, Version = Version + 1 }, []);
            case "Deadline" when expired && Phase is not (CheckoutPhase.Confirmed or CheckoutPhase.Preparing
                or CheckoutPhase.Ready or CheckoutPhase.Completed or CheckoutPhase.OutForDelivery) && !terminal:
                return Compensate(s, commands);
            default: return (this, []);
        }
        return (s with { Version = Version + 1 }, commands.ToArray());
    }

    private (CheckoutProcess, string[]) Compensate(CheckoutProcess s, List<string> commands)
    {
        if (s.Inventory == ResourceState.Held) commands.Add("ReleaseInventory.v1");
        if (s.Kitchen == ResourceState.Held) commands.Add("CancelKitchenAcceptance.v1");
        if (s.Paid && !s.Refunded) commands.Add("RefundPayment.v1");
        if (s.PaymentRequested && !s.PaymentResolved) commands.Add("ReconcilePayment.v1");
        if (s.CodRequested && !s.CodCancelled) commands.Add("CancelCodPayment.v1");
        if (s.Promotion is not null && s.PromotionState is ResourceState.Unknown or ResourceState.Held) commands.Add("ReleasePromotion.v1");
        var unresolved = s.InventoryRequested && s.Inventory == ResourceState.Unknown
            || (s.Inventory is ResourceState.Held or ResourceState.Committed)
            || (s.Kitchen is ResourceState.Held)
            || (s.KitchenRequested && s.Kitchen == ResourceState.Unknown)
            || (s.PaymentRequested && !s.PaymentResolved);
        unresolved |= s.CodRequested && !s.CodCancelled;
        unresolved |= s.Promotion is not null && s.PromotionState is ResourceState.Unknown or ResourceState.Held;
        var phase = s.Paid && !s.Refunded ? CheckoutPhase.RefundPending
            : s.Inventory == ResourceState.Committed || s.PromotionState == ResourceState.Committed || (s.PaymentRequested && !s.PaymentResolved) ? CheckoutPhase.ManualReview
            : unresolved ? CheckoutPhase.Compensating : CheckoutPhase.Cancelled;
        if (phase == CheckoutPhase.Cancelled && Phase != CheckoutPhase.Cancelled) commands.Add("OrderCancelled");
        return (s with { Phase = phase, Version = Version + 1 }, commands.ToArray());
    }
}
