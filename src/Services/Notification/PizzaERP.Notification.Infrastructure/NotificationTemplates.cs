using PizzaERP.Notification.Application;
namespace PizzaERP.Notification.Infrastructure;
public static class NotificationTemplates
{
    public static readonly string[] Kinds = ["OrderConfirmed", "OrderReady", "OrderOutForDelivery", "OrderCompleted", "OrderCancelled"];
    public static TemplateView BuiltIn(string kind) => new(kind, 0, "Cập nhật đơn {orderId}", kind switch
    {
        "OrderConfirmed" => "Đơn {orderId} đã được xác nhận.",
        "OrderReady" => "Đơn {orderId} đã sẵn sàng bàn giao.",
        "OrderOutForDelivery" => "Đơn {orderId} đã được giao cho người vận chuyển.",
        "OrderCompleted" => "Đơn {orderId} đã được bàn giao hoặc khách đã nhận hàng.",
        "OrderCancelled" => "Đơn {orderId} đã được hủy.",
        _ => throw new NotificationFault(400, "unknown_notification_template")
    });
    public static void Validate(string kind, string subject, string body)
    {
        if (!Kinds.Contains(kind) || string.IsNullOrWhiteSpace(subject) || subject.Length > 100 || string.IsNullOrWhiteSpace(body) || body.Length > 1000
            || Render(subject, Guid.Empty).Length > 100 || Render(body, Guid.Empty).Length > 1000
            || subject.Contains('\r') || subject.Contains('\n') || (subject + body).Replace("{orderId}", "").Any(c => c is '{' or '}'))
            throw new NotificationFault(400, "invalid_notification_template");
    }
    public static string Render(string text, Guid order) => text.Replace("{orderId}", order.ToString("D"));
}
