namespace PizzaERP.Payment.Application;
public sealed record VnPayOptions(string TmnCode,string HashSecret,string ReturnUrl,
 string PaymentUrl="https://sandbox.vnpayment.vn/paymentv2/vpcpay.html",
 string ApiUrl="https://sandbox.vnpayment.vn/merchant_webapi/api/transaction");
public sealed record PaymentLink(Guid AttemptId,decimal Amount,string ClientIp,DateTimeOffset CreatedAt,DateTimeOffset ExpiresAt);
public sealed record VnPayResult(string TxnRef,long Amount,string TransactionNo,string ResponseCode,string TransactionStatus,string PayDate);
public interface IVnPayGateway
{
 string CreatePaymentUrl(PaymentLink payment);
 VnPayResult ValidateNotification(IReadOnlyDictionary<string,string> values);
 Task<VnPayResult> QueryAsync(string txnRef,string transactionDate,string ipAddress,CancellationToken token);
}
