using PizzaERP.Observability;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Data.SqlClient;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Payment.Application;
using PizzaERP.Payment.Infrastructure;
var builder=WebApplication.CreateBuilder(args);
builder.AddPizzaTelemetry("pizza-payment-api");
builder.Services.AddProblemDetails();
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o=>{
 o.Authority=builder.Configuration["Authentication:Authority"];
 o.Audience="pizza-payment";o.MapInboundClaims=false;o.RequireHttpsMetadata=!(builder.Environment.IsDevelopment()&&builder.Configuration.GetValue<bool>("Authentication:AllowHttpDevelopment"));
});
builder.Services.AddAuthorization(o=>
{
 o.AddPolicy("checkout.internal",p=>p.RequireAuthenticatedUser().RequireAssertion(c=>c.User.FindAll("scope").SelectMany(x=>x.Value.Split(' ')).Contains("checkout.internal")));
 foreach(var permission in new[]{"payment.cod.read","payment.cod.collect","payment.cod.refund"})
  o.AddPolicy(permission,p=>p.RequireAuthenticatedUser().RequireClaim("permission",permission).RequireAssertion(c=>
   c.User.FindAll("scope").SelectMany(x=>x.Value.Split(' ')).Contains("payment")&&
   c.User.HasClaim("tenant_host",c.Resource is HttpContext h?h.Request.Host.Host.ToLowerInvariant().TrimEnd('.'):"")));
});
builder.Services.AddSingleton(sp=>new MessageStore(sp.GetRequiredService<IConfiguration>().GetConnectionString("Payment") ?? throw new InvalidOperationException("Configure Payment database credentials.")));
builder.Services.AddSingleton(sp=>{var config=sp.GetRequiredService<IConfiguration>();return new VnPayOptions(config["VnPay:TmnCode"]??"",config["VnPay:HashSecret"]??"",config["VnPay:ReturnUrl"]??"");});
builder.Services.AddHttpClient<IVnPayGateway,VnPayGateway>(client=>client.Timeout=TimeSpan.FromSeconds(10));
builder.Services.AddScoped<VnPayPaymentStore>();
builder.Services.AddScoped(sp=>
{
 var config=sp.GetRequiredService<IConfiguration>();
 CodPaymentStore.RequireDatabase(config.GetConnectionString("Payment")??"",config["Payment:ExpectedDatabase"]??"");
 return new CodPaymentStore(sp.GetRequiredService<MessageStore>());
});
var app=builder.Build();
if(args.Contains("--initialize-cod"))
{
 await CodPaymentStore.InitializeAsync(app.Configuration.GetConnectionString("Payment")??throw new InvalidOperationException("Configure Payment DB."),
  app.Configuration["Payment:ExpectedDatabase"]??throw new InvalidOperationException("Set Payment:ExpectedDatabase.")); return;
}
if(args.Contains("--initialize-database")){await using var scope=app.Services.CreateAsyncScope();await scope.ServiceProvider.GetRequiredService<VnPayPaymentStore>().InitializeAsync();return;}
app.UseExceptionHandler();
app.Use(async(http,next)=>
{
 http.Response.Headers.CacheControl="no-store";
 try{await next(http);}
 catch(CodFault e){await Results.Problem(statusCode:e.Status,title:e.Message).ExecuteAsync(http);}
 catch(SqlException e)when(e.Number is 2601 or 2627){await Results.Problem(statusCode:409,title:"receipt_conflict").ExecuteAsync(http);}
 catch(SqlException){await Results.Problem(statusCode:503,title:"payment_unavailable").ExecuteAsync(http);}
});
app.UseAuthentication();app.UseAuthorization();
app.MapGet("/health/live",()=>Results.Ok(new {service="payment"}));
app.MapGet("/health/ready",async(IServiceProvider services,IConfiguration configuration,CancellationToken ct)=>{
 var issuer=configuration["Authentication:Authority"];
 if(string.IsNullOrWhiteSpace(configuration.GetConnectionString("Payment")) ||
    !Uri.TryCreate(issuer,UriKind.Absolute,out var issuerUri) || issuerUri.Scheme!="https")return Results.StatusCode(503);
 if(!configuration.GetValue<bool>("Payment:OnlineEnabled"))
 {
  try{
   CodPaymentStore.RequireDatabase(configuration.GetConnectionString("Payment")!,configuration["Payment:ExpectedDatabase"]??"");
   await using var db=await services.GetRequiredService<MessageStore>().OpenAsync(ct);
   await using var check=db.CreateCommand();check.CommandText="SELECT TOP(0) OrderId FROM Payment.CodReceivables; SELECT TOP(0) Id FROM Payment.CodLedger; IF NOT EXISTS(SELECT 1 FROM Payment.CodSchemaVersions WHERE Version=1) THROW 51000,'COD schema missing',1;";
   await check.ExecuteNonQueryAsync(ct);return Results.Ok();
  }catch{return Results.StatusCode(503);}
 }
 var config=services.GetRequiredService<VnPayOptions>();
 if(string.IsNullOrWhiteSpace(config.HashSecret) || string.IsNullOrWhiteSpace(config.TmnCode) ||
    !Uri.TryCreate(config.ReturnUrl,UriKind.Absolute,out var returnUri) || returnUri.Scheme!="https")return Results.StatusCode(503);
 try{
  await using var c=await services.GetRequiredService<MessageStore>().OpenAsync(ct);
  await using var command=c.CreateCommand();command.CommandText="SELECT TOP(1) AttemptId FROM Payment.Attempts";
  await command.ExecuteScalarAsync(ct);return Results.Ok();
 }catch{return Results.StatusCode(503);}
});
app.MapPost("/api/payments/sessions",async(CreateSession input,ClaimsPrincipal user,VnPayPaymentStore store,CancellationToken ct)=>{
 if(!app.Configuration.GetValue<bool>("Payment:OnlineEnabled"))return Results.Problem(statusCode:409,title:"online_payment_deferred");
 if(!Guid.TryParse(user.FindFirstValue("tenant"),out var tenant))return Results.Forbid();
 var result=await store.CreateAsync(tenant,input.OrderId,input.ActorId,input.AttemptId,input.Amount,input.ClientIp,input.ExpiresAt,ct);return Results.Ok(result);
}).RequireAuthorization("checkout.internal");
app.MapGet("/api/payments/orders/{order:guid}",async(Guid order,ClaimsPrincipal user,VnPayPaymentStore store,CancellationToken ct)=>{
 if(!Guid.TryParse(user.FindFirstValue("tenant"),out var tenant) || !Guid.TryParse(user.FindFirstValue("sub"),out var actor))return Results.Forbid();
 var result=await store.FindAsync(tenant,order,actor,ct);return result is null?Results.NotFound():Results.Ok(result);
}).RequireAuthorization();
app.MapGet("/api/payments/cod/orders/{order:guid}",async(Guid order,HttpContext http,CodPaymentStore store,CancellationToken ct)=>
 await store.FindAsync(CodUser(http.User),order,http.User.HasClaim("permission","payment.cod.read.all"),ct) is {} value?Results.Ok(value):Results.NotFound())
 .RequireAuthorization("payment.cod.read");
app.MapPost("/api/payments/cod/orders/{order:guid}/collect",async(Guid order,CodReceipt input,ClaimsPrincipal user,CodPaymentStore store,CancellationToken ct)=>
 Results.Ok(await store.CollectAsync(CodUser(user),order,input,ct))).RequireAuthorization("payment.cod.collect");
app.MapPost("/api/payments/cod/orders/{order:guid}/cash-refund",async(Guid order,CodCashRefund input,ClaimsPrincipal user,CodPaymentStore store,CancellationToken ct)=>
 Results.Ok(await store.RecordCashRefundAsync(CodUser(user),order,input,ct))).RequireAuthorization("payment.cod.refund");
app.MapGet("/api/payments/vnpay/ipn",async(HttpRequest request,VnPayPaymentStore store,CancellationToken ct)=>{
 if(request.Query.Any(x=>x.Value.Count!=1))return Results.Json(new {RspCode="97",Message="Duplicate query parameter"},new System.Text.Json.JsonSerializerOptions {PropertyNamingPolicy=null});
 var data=request.Query.ToDictionary(x=>x.Key,x=>x.Value.ToString(),StringComparer.Ordinal);
 var result=await store.ApplyIpnAsync(data,ct);return Results.Json(new {result.RspCode,result.Message},new System.Text.Json.JsonSerializerOptions {PropertyNamingPolicy=null});
}).AllowAnonymous();
// Browser ReturnUrl is informational only. Only verified IPN/reconciliation updates payment state.
app.MapReportingSourceExport("payment", "/api/payments", () =>
{
 var connection=app.Configuration.GetConnectionString("Payment")??throw new InvalidOperationException("Configure Payment database credentials.");
 CodPaymentStore.RequireDatabase(connection,app.Configuration["Payment:ExpectedDatabase"]??"");return connection;
}, new HashSet<string> { "PaymentCodCollected", "PaymentCodRefunded", "PaymentCaptured", "PaymentCapturedLate", "RefundCompleted", "PaymentRefunded.v1" });
app.Run();
static CodActor CodUser(ClaimsPrincipal user)
{
 if(!Guid.TryParse(user.FindFirstValue("tenant"),out var tenant)||tenant==Guid.Empty||
    !Guid.TryParse(user.FindFirstValue("sub"),out var actor)||actor==Guid.Empty)throw new CodFault(403,"cod_actor_required");
 return new(tenant,actor,user.HasClaim("all_stores","true"),user.FindAll("store").Select(c=>int.TryParse(c.Value,out var n)?n:0).Where(n=>n>0).ToHashSet());
}
public sealed record CreateSession(Guid OrderId,Guid ActorId,Guid AttemptId,decimal Amount,string ClientIp,DateTimeOffset ExpiresAt);
public partial class Program;
