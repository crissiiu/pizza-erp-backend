using System.Globalization;
using Microsoft.Data.SqlClient;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Payment.Application;
namespace PizzaERP.Payment.Infrastructure;
public sealed record PaymentSession(Guid AttemptId,Guid OrderId,Guid ActorId,Guid TenantId,decimal Amount,string Status,string Url,DateTimeOffset ExpiresAt);
public sealed class VnPayPaymentStore(MessageStore messages,IVnPayGateway gateway)
{
 public async Task InitializeAsync(CancellationToken token=default)
 {
  await messages.InitializeAsync(token);await using var c=await messages.OpenAsync(token);await using var cmd=c.CreateCommand();
  cmd.CommandText="""
   IF SCHEMA_ID('Payment') IS NULL EXEC('CREATE SCHEMA Payment');
   IF OBJECT_ID('Payment.Attempts') IS NULL CREATE TABLE Payment.Attempts(
     AttemptId uniqueidentifier NOT NULL PRIMARY KEY,TenantId uniqueidentifier NOT NULL,OrderId uniqueidentifier NOT NULL,
     ActorId uniqueidentifier NOT NULL,Amount decimal(18,0) NOT NULL CHECK(Amount>0),Status nvarchar(30) NOT NULL,
     PaymentUrl nvarchar(max) NOT NULL,CreatedAt datetimeoffset NOT NULL,ExpiresAt datetimeoffset NOT NULL,
     Version bigint NOT NULL DEFAULT 1,TransactionNo nvarchar(100) NULL,PayDate nvarchar(14) NULL,CONSTRAINT UQ_Payment_Order UNIQUE(TenantId,OrderId));
   """;
  await cmd.ExecuteNonQueryAsync(token);
 }
 public async Task<PaymentSession> CreateAsync(Guid tenant,Guid order,Guid actor,Guid attempt,decimal amount,string ip,DateTimeOffset expiry,CancellationToken token)
 {
  if(new[]{tenant,order,actor,attempt}.Any(x=>x==Guid.Empty) || expiry<=DateTimeOffset.UtcNow)throw new ArgumentException("Invalid payment request.");
  await using var c=await messages.OpenAsync(token);await using var tx=(SqlTransaction)await c.BeginTransactionAsync(System.Data.IsolationLevel.Serializable,token);
  var existing=await FindAsync(c,tx,tenant,order,true,token);
  if(existing is not null){if(existing.Amount!=amount || existing.ActorId!=actor || existing.AttemptId!=attempt)throw new InvalidOperationException("Conflicting payment request for order.");await tx.CommitAsync(token);return existing;}
  var now=DateTimeOffset.UtcNow;var url=gateway.CreatePaymentUrl(new(attempt,amount,ip,now,expiry));
  await using var cmd=new SqlCommand("INSERT Payment.Attempts(AttemptId,TenantId,OrderId,ActorId,Amount,Status,PaymentUrl,CreatedAt,ExpiresAt) VALUES(@id,@tenant,@order,@actor,@amount,'Pending',@url,@now,@expiry)",c,tx);
  cmd.Parameters.AddWithValue("@id",attempt);cmd.Parameters.AddWithValue("@tenant",tenant);cmd.Parameters.AddWithValue("@order",order);cmd.Parameters.AddWithValue("@actor",actor);cmd.Parameters.AddWithValue("@amount",amount);cmd.Parameters.AddWithValue("@url",url);cmd.Parameters.AddWithValue("@now",now);cmd.Parameters.AddWithValue("@expiry",expiry);await cmd.ExecuteNonQueryAsync(token);
  await tx.CommitAsync(token);return new(attempt,order,actor,tenant,amount,"Pending",url,expiry);
 }
 public async Task<PaymentSession?> FindAsync(Guid tenant,Guid order,Guid actor,CancellationToken token)
 {
  await using var c=await messages.OpenAsync(token);var value=await FindAsync(c,null,tenant,order,false,token);return value?.ActorId==actor?value:null;
 }
 private static async Task<PaymentSession?> FindAsync(SqlConnection c,SqlTransaction? tx,Guid tenant,Guid order,bool locked,CancellationToken token)
 {
  await using var cmd=new SqlCommand("SELECT AttemptId,OrderId,ActorId,TenantId,Amount,Status,PaymentUrl,ExpiresAt FROM Payment.Attempts"+(locked?" WITH(UPDLOCK,HOLDLOCK)":"")+" WHERE TenantId=@tenant AND OrderId=@order",c,tx);
  cmd.Parameters.AddWithValue("@tenant",tenant);cmd.Parameters.AddWithValue("@order",order);await using var r=await cmd.ExecuteReaderAsync(token);
  return await r.ReadAsync(token)?new(r.GetGuid(0),r.GetGuid(1),r.GetGuid(2),r.GetGuid(3),r.GetDecimal(4),r.GetString(5),r.GetString(6),r.GetFieldValue<DateTimeOffset>(7)):null;
 }
 public async Task<(string RspCode,string Message)> ApplyIpnAsync(IReadOnlyDictionary<string,string> values,CancellationToken token)
 {
  VnPayResult notification;
  try{notification=gateway.ValidateNotification(values);}catch(InvalidDataException){return ("97","Invalid signature or notification");}
  var id=Guid.ParseExact(notification.TxnRef,"N");
  await using var c=await messages.OpenAsync(token);await using var tx=(SqlTransaction)await c.BeginTransactionAsync(System.Data.IsolationLevel.Serializable,token);
  Guid tenant,order;decimal amount;string status;DateTimeOffset expiry;long version;
  await using(var cmd=new SqlCommand("SELECT TenantId,OrderId,Amount,Status,ExpiresAt,Version FROM Payment.Attempts WITH(UPDLOCK,HOLDLOCK) WHERE AttemptId=@id",c,tx))
  {
   cmd.Parameters.AddWithValue("@id",id);await using var r=await cmd.ExecuteReaderAsync(token);
   if(!await r.ReadAsync(token)){await r.DisposeAsync();await tx.RollbackAsync(token);return ("01","Order not found");}
   tenant=r.GetGuid(0);order=r.GetGuid(1);amount=r.GetDecimal(2);status=r.GetString(3);expiry=r.GetFieldValue<DateTimeOffset>(4);version=r.GetInt64(5);
  }
  if(checked((long)(amount*100))!=notification.Amount){await tx.RollbackAsync(token);return ("04","Invalid amount");}
  if(status is "Paid" or "PaidLate"){await tx.CommitAsync(token);return ("02","Already confirmed");}
  var succeeded=notification.ResponseCode=="00" && notification.TransactionStatus=="00";
  // A signed success after an earlier failure is recorded for reconciliation; it is never discarded.
  var newStatus=succeeded?(DateTimeOffset.UtcNow>=expiry?"PaidLate":"Paid"):"Failed";
  if(status==newStatus){await tx.CommitAsync(token);return ("02","Already confirmed");}
  await using(var update=new SqlCommand("UPDATE Payment.Attempts SET Status=@status,TransactionNo=@transaction,PayDate=@date,Version=Version+1 WHERE AttemptId=@id",c,tx))
  {
   update.Parameters.AddWithValue("@id",id);update.Parameters.AddWithValue("@status",newStatus);update.Parameters.AddWithValue("@transaction",notification.TransactionNo);update.Parameters.AddWithValue("@date",notification.PayDate);await update.ExecuteNonQueryAsync(token);
  }
  var type=newStatus switch {"Paid"=>"PaymentCaptured","PaidLate"=>"PaymentCapturedLate",_=>"PaymentFailed"};
  var message=IntegrationMessage.Create(type,tenant,order,version+1,new {attemptId=id,amount,currency="VND",transactionNo=notification.TransactionNo,status=newStatus});
  await MessageStore.EnqueueAsync(c,tx,"pizza.payment.events.v1",message,token);await tx.CommitAsync(token);return ("00","Confirm success");
 }
}
