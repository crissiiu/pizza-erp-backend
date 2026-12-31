namespace PizzaERP.Notification.Domain;

public enum ProviderDisposition { Accepted, Delivered, TransientFailure, PermanentFailure, Unknown }
public static class DeliveryPolicy
{
    public static string Complete(ProviderDisposition outcome, bool safeToRepeat, int runAttempts, int maximumAttempts, bool expired)
    {
        if (runAttempts < 1 || maximumAttempts < 1) throw new ArgumentException("Positive attempts required.");
        return outcome switch
        {
            ProviderDisposition.Delivered => "Delivered",
            ProviderDisposition.Accepted => "Submitted",
            ProviderDisposition.PermanentFailure => "DeadLetter",
            ProviderDisposition.Unknown when !safeToRepeat => "ManualReview",
            _ => runAttempts >= maximumAttempts || expired ? "DeadLetter" : "RetryPending"
        };
    }
}
