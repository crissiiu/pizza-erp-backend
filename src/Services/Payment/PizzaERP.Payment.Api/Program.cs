using PizzaERP.Observability;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Payment.Application;
using PizzaERP.Payment.Infrastructure;
var builder=WebApplication.CreateBuilder(args);
builder.AddPizzaTelemetry("pizza-payment-api");
builder.Services.AddProblemDetails();
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o=>{
 o.Authority=builder.Configuration["Authentication:Authority"];
 o.Audience="pizza-payment";o.MapInboundClaims=false;o.RequireHttpsMetadata=true;
});
builder.Services.AddAuthorization(o=>o.AddPolicy("checkout.internal",p=>p.RequireAuthenticatedUser().RequireAssertion(c=>c.User.FindAll("scope").SelectMany(x=>x.Value.Split(' ')).Contains("checkout.internal"))));
builder.Services.AddSingleton(sp=>new MessageStore(sp.GetRequiredService<IConfiguration>().GetConnectionString("Payment") ?? throw new InvalidOperationException("Configure Payment database credentials.")));
builder.Services.AddSingleton(sp=>{var config=sp.GetRequiredService<IConfiguration>();return new VnPayOptions(config["VnPay:TmnCode"]??"",config["VnPay:HashSecret"]??"",config["VnPay:ReturnUrl"]??"");});
builder.Services.AddHttpClient<IVnPayGateway,VnPayGateway>(client=>client.Timeout=TimeSpan.FromSeconds(10));
builder.Services.AddScoped<VnPayPaymentStore>();
var app=builder.Build();
if(args.Contains("--initialize-database")){await using var scope=app.Services.CreateAsyncScope();await scope.ServiceProvider.GetRequiredService<VnPayPaymentStore>().InitializeAsync();return;}
app.UseExceptionHandler();app.UseAuthentication();app.UseAuthorization();
app.MapGet("/health/live",()=>Results.Ok(new {service="payment"}));
app.MapGet("/health/ready",async(IServiceProvider services,IConfiguration configuration,CancellationToken ct)=>{
 var issuer=configuration["Authentication:Authority"];
 if(string.IsNullOrWhiteSpace(configuration.GetConnectionString("Payment")) ||
    !Uri.TryCreate(issuer,UriKind.Absolute,out var issuerUri) || issuerUri.Scheme!="https")return Results.StatusCode(503);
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
 if(!Guid.TryParse(user.FindFirstValue("tenant"),out var tenant))return Results.Forbid();
 var result=await store.CreateAsync(tenant,input.OrderId,input.ActorId,input.AttemptId,input.Amount,input.ClientIp,input.ExpiresAt,ct);return Results.Ok(result);
}).RequireAuthorization("checkout.internal");
app.MapGet("/api/payments/orders/{order:guid}",async(Guid order,ClaimsPrincipal user,VnPayPaymentStore store,CancellationToken ct)=>{
 if(!Guid.TryParse(user.FindFirstValue("tenant"),out var tenant) || !Guid.TryParse(user.FindFirstValue("sub"),out var actor))return Results.Forbid();
 var result=await store.FindAsync(tenant,order,actor,ct);return result is null?Results.NotFound():Results.Ok(result);
}).RequireAuthorization();
app.MapGet("/api/payments/vnpay/ipn",async(HttpRequest request,VnPayPaymentStore store,CancellationToken ct)=>{
 if(request.Query.Any(x=>x.Value.Count!=1))return Results.Json(new {RspCode="97",Message="Duplicate query parameter"},new System.Text.Json.JsonSerializerOptions {PropertyNamingPolicy=null});
 var data=request.Query.ToDictionary(x=>x.Key,x=>x.Value.ToString(),StringComparer.Ordinal);
 var result=await store.ApplyIpnAsync(data,ct);return Results.Json(new {result.RspCode,result.Message},new System.Text.Json.JsonSerializerOptions {PropertyNamingPolicy=null});
}).AllowAnonymous();
// Browser ReturnUrl is informational only. Only verified IPN/reconciliation updates payment state.
app.Run();
public sealed record CreateSession(Guid OrderId,Guid ActorId,Guid AttemptId,decimal Amount,string ClientIp,DateTimeOffset ExpiresAt);
public partial class Program;
