using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PizzaERP.Payment.Application;
namespace PizzaERP.Payment.Infrastructure;

// Protocol implementation for VNPAY PAY 2.1.0, not an authorize/capture PSP adapter.
public sealed class VnPayGateway(HttpClient http,VnPayOptions options) : IVnPayGateway
{
    public string CreatePaymentUrl(PaymentLink payment)
    {
        ValidateOptions();
        if(payment.AttemptId==Guid.Empty || payment.Amount<=0 || decimal.Truncate(payment.Amount)!=payment.Amount
          || payment.ExpiresAt<=payment.CreatedAt || !IPAddress.TryParse(payment.ClientIp,out _))throw new ArgumentException("Invalid VNPAY payment.");
        var data=new SortedDictionary<string,string>(StringComparer.Ordinal)
        {
            ["vnp_Version"]="2.1.0",["vnp_Command"]="pay",["vnp_TmnCode"]=options.TmnCode,
            ["vnp_Amount"]=checked((long)(payment.Amount*100)).ToString(CultureInfo.InvariantCulture),
            ["vnp_CreateDate"]=Date(payment.CreatedAt),["vnp_ExpireDate"]=Date(payment.ExpiresAt),
            ["vnp_CurrCode"]="VND",["vnp_IpAddr"]=payment.ClientIp,["vnp_Locale"]="vn",
            ["vnp_OrderInfo"]="Thanh toan PizzaERP "+payment.AttemptId.ToString("N"),["vnp_OrderType"]="other",
            ["vnp_ReturnUrl"]=options.ReturnUrl,["vnp_TxnRef"]=payment.AttemptId.ToString("N")
        };
        var query=Canonical(data);
        return options.PaymentUrl+"?"+query+"&vnp_SecureHash="+Sign(query);
    }
    public VnPayResult ValidateNotification(IReadOnlyDictionary<string,string> values)
    {
        ValidateOptions();
        if(!values.TryGetValue("vnp_SecureHash",out var signature))throw new InvalidDataException("Missing signature.");
        var data=values.Where(x=>x.Key.StartsWith("vnp_",StringComparison.Ordinal) && x.Key is not ("vnp_SecureHash" or "vnp_SecureHashType"));
        Verify(Canonical(data),signature);
        if(Get(values,"vnp_TmnCode")!=options.TmnCode)throw new InvalidDataException("Merchant mismatch.");
        return Parse(values);
    }
    public async Task<VnPayResult> QueryAsync(string txnRef,string transactionDate,string ipAddress,CancellationToken token)
    {
        ValidateOptions();
        if(!Guid.TryParseExact(txnRef,"N",out _) || !DateTime.TryParseExact(transactionDate,"yyyyMMddHHmmss",CultureInfo.InvariantCulture,DateTimeStyles.None,out _) || !IPAddress.TryParse(ipAddress,out _))throw new ArgumentException("Invalid query.");
        var requestId=Guid.NewGuid().ToString("N");var created=Date(DateTimeOffset.UtcNow);var info="Query PizzaERP "+txnRef;
        var data=new Dictionary<string,string>
        {
            ["vnp_RequestId"]=requestId,["vnp_Version"]="2.1.0",["vnp_Command"]="querydr",["vnp_TmnCode"]=options.TmnCode,
            ["vnp_TxnRef"]=txnRef,["vnp_OrderInfo"]=info,["vnp_TransactionDate"]=transactionDate,["vnp_CreateDate"]=created,["vnp_IpAddr"]=ipAddress
        };
        data["vnp_SecureHash"]=Sign(string.Join('|',requestId,"2.1.0","querydr",options.TmnCode,txnRef,transactionDate,created,ipAddress,info));
        using var response=await http.PostAsJsonAsync(options.ApiUrl,data,token);response.EnsureSuccessStatusCode();
        var result=await response.Content.ReadFromJsonAsync<Dictionary<string,JsonElement>>(cancellationToken:token) ?? throw new InvalidDataException("Empty query response.");
        var fields=result.ToDictionary(x=>x.Key,x=>x.Value.ValueKind==JsonValueKind.String?x.Value.GetString()!:x.Value.ToString());
        var keys=new[]{"vnp_ResponseId","vnp_Command","vnp_ResponseCode","vnp_Message","vnp_TmnCode","vnp_TxnRef","vnp_Amount","vnp_BankCode","vnp_PayDate","vnp_TransactionNo","vnp_TransactionType","vnp_TransactionStatus","vnp_OrderInfo","vnp_PromotionCode","vnp_PromotionAmount"};
        Verify(string.Join('|',keys.Select(k=>fields.GetValueOrDefault(k,""))),Get(fields,"vnp_SecureHash"));
        if(Get(fields,"vnp_TmnCode")!=options.TmnCode || Get(fields,"vnp_TxnRef")!=txnRef)throw new InvalidDataException("Query transaction mismatch.");
        return Parse(fields);
    }
    private static VnPayResult Parse(IReadOnlyDictionary<string,string> data)
    {
        var reference=Get(data,"vnp_TxnRef");
        if(!Guid.TryParseExact(reference,"N",out _) || !long.TryParse(Get(data,"vnp_Amount"),NumberStyles.None,CultureInfo.InvariantCulture,out var amount) || amount<=0)throw new InvalidDataException("Invalid transaction identity or amount.");
        return new(reference,amount,Get(data,"vnp_TransactionNo"),Get(data,"vnp_ResponseCode"),Get(data,"vnp_TransactionStatus"),Get(data,"vnp_PayDate"));
    }
    private void ValidateOptions()
    {
        if(string.IsNullOrWhiteSpace(options.TmnCode) || string.IsNullOrWhiteSpace(options.HashSecret))throw new InvalidOperationException("Configure VnPay merchant credentials in secrets.");
        foreach(var url in new[]{options.PaymentUrl,options.ApiUrl,options.ReturnUrl})if(!Uri.TryCreate(url,UriKind.Absolute,out var uri) || uri.Scheme!=Uri.UriSchemeHttps)throw new InvalidOperationException("VNPAY URLs must use HTTPS.");
    }
    private static string Get(IReadOnlyDictionary<string,string> data,string name)=>data.TryGetValue(name,out var value)?value:throw new InvalidDataException("Missing "+name);
    private static string Date(DateTimeOffset time)=>time.ToOffset(TimeSpan.FromHours(7)).ToString("yyyyMMddHHmmss",CultureInfo.InvariantCulture);
    private static string Canonical(IEnumerable<KeyValuePair<string,string>> values)=>string.Join('&',values.Where(x=>!string.IsNullOrEmpty(x.Value)).OrderBy(x=>x.Key,StringComparer.Ordinal).Select(x=>WebUtility.UrlEncode(x.Key)+"="+WebUtility.UrlEncode(x.Value)));
    private string Sign(string value)=>Convert.ToHexString(HMACSHA512.HashData(Encoding.UTF8.GetBytes(options.HashSecret),Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private void Verify(string value,string signature)
    {
        byte[] expected=Convert.FromHexString(Sign(value)),actual;
        try {actual=Convert.FromHexString(signature);}catch(FormatException){throw new InvalidDataException("Invalid signature format.");}
        if(!CryptographicOperations.FixedTimeEquals(expected,actual))throw new InvalidDataException("Invalid VNPAY signature.");
    }
}
