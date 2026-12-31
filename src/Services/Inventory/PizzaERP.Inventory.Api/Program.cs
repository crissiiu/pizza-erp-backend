using PizzaERP.Observability;
using OpenTelemetry.Metrics;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Data.SqlClient;
using PizzaERP.Inventory.Application;
using PizzaERP.Inventory.Infrastructure;
using PizzaERP.Messaging.Kafka;
var builder=WebApplication.CreateBuilder(args);
builder.AddPizzaTelemetry("pizza-inventory-api");
builder.Services.AddOpenTelemetry().WithMetrics(m=>m.AddMeter("PizzaERP.Inventory"));
static string Connection(IConfiguration config)=>config.GetConnectionString("Inventory")??throw new InvalidOperationException("Configure ConnectionStrings:Inventory.");
if(args.Contains("--initialize-inventory"))
{
    await InventoryDatabase.InitializeAsync(Connection(builder.Configuration),builder.Configuration["Inventory:ExpectedDatabase"]??throw new InvalidOperationException("Set Inventory:ExpectedDatabase."));return;
}
if(args.Contains("--import-recipes"))
{
    var connection=Connection(builder.Configuration);
    InventoryDatabase.Require(connection,builder.Configuration["Inventory:ExpectedDatabase"]??throw new InvalidOperationException("Set Inventory:ExpectedDatabase."));
    if(!builder.Configuration.GetValue<bool>("Inventory:SourceWriterStopped"))throw new InvalidOperationException("Offline bootstrap requires reviewed stopped source writer.");
    var path=builder.Configuration["Inventory:RecipeImportFile"]??throw new InvalidOperationException("Set Inventory:RecipeImportFile.");
    var snapshot=System.Text.Json.JsonSerializer.Deserialize<RecipeBootstrapSnapshot>(await File.ReadAllTextAsync(path),IntegrationMessage.Json)??throw new InvalidDataException("Snapshot required.");
    await RecipeBootstrap.ImportAsync(new MessageStore(connection),snapshot);Console.WriteLine($"Recipe bootstrap complete: {snapshot.Messages.Count} snapshots at watermark {snapshot.Watermark}.");return;
}
builder.WebHost.ConfigureKestrel(o=>o.Limits.MaxRequestBodySize=65536);
builder.Services.AddProblemDetails();
builder.Services.AddSingleton(sp=>new SqlStockReservationRepository(new MessageStore(Connection(sp.GetRequiredService<IConfiguration>()))));
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o=>
{
    o.Authority=builder.Configuration["Authentication:Authority"]??throw new InvalidOperationException("Configure Authentication:Authority.");
    o.Audience="pizza-inventory";o.MapInboundClaims=false;
    o.RequireHttpsMetadata=!(builder.Environment.IsDevelopment()&&builder.Configuration.GetValue<bool>("Authentication:AllowHttpDevelopment"));
    o.TokenValidationParameters=new(){ValidateIssuer=true,ValidateAudience=true,ValidateLifetime=true,ClockSkew=TimeSpan.FromSeconds(15)};
    o.Events=new JwtBearerEvents{OnTokenValidated=context=>
    {
        var host=context.HttpContext.Request.Host.Host.ToLowerInvariant().TrimEnd('.');
        if(!Guid.TryParse(context.Principal?.FindFirstValue("tenant"),out var tenant)||tenant==Guid.Empty||!context.Principal!.HasClaim("tenant_host",host))context.Fail("Signed tenant host required.");
        return Task.CompletedTask;
    }};
});
builder.Services.AddAuthorization(o=>
{
    foreach(var permission in new[]{"inventory.read","inventory.write","inventory.reserve","inventory.commit","inventory.release"})
        o.AddPolicy(permission,p=>p.RequireAuthenticatedUser().RequireAssertion(c=>c.User.FindAll("scope").SelectMany(s=>s.Value.Split(' ')).Contains("inventory")&&c.User.HasClaim("permission",permission)));
});
var app=builder.Build();
InventoryDatabase.Require(Connection(app.Configuration),app.Configuration["Inventory:ExpectedDatabase"]??throw new InvalidOperationException("Set Inventory:ExpectedDatabase."));
app.Use(async(http,next)=>
{
    http.Response.Headers.CacheControl="no-store";
    try{await next(http);}
    catch(InventoryFault e){await Results.Problem(statusCode:e.Status,title:e.Code).ExecuteAsync(http);}
    catch(Exception e)when(e is ArgumentException or OverflowException or System.Text.Json.JsonException){await Results.Problem(statusCode:400,title:"invalid_inventory_input").ExecuteAsync(http);}
    catch(InvalidDataException){await Results.Problem(statusCode:409,title:"inventory_unit_conflict").ExecuteAsync(http);}
    catch(InvalidOperationException){await Results.Problem(statusCode:409,title:"reservation_transition_conflict").ExecuteAsync(http);}
    catch(SqlException e){app.Logger.LogError(e,"Inventory SQL unavailable");await Results.Problem(statusCode:503,title:"inventory_unavailable").ExecuteAsync(http);}
});
app.UseAuthentication();app.UseAuthorization();
app.MapGet("/health/live",()=>Results.Ok(new{service="Inventory"}));
app.MapGet("/health/ready",async(CancellationToken token)=>
{
    try
    {
        await using var c=new SqlConnection(Connection(app.Configuration));await c.OpenAsync(token);
        await using var cmd=new SqlCommand("SELECT TOP(0) Fingerprint,Reason FROM Inventory.Reservations; SELECT TOP(0) Snapshot FROM Inventory.Recipes; SELECT TOP(0) Id FROM Inventory.Ledger; SELECT TOP(0) Envelope FROM Messaging.Outbox; IF NOT EXISTS(SELECT 1 FROM Inventory.SchemaVersions WHERE Version=1) THROW 51000,'Inventory schema missing',1;",c);await cmd.ExecuteNonQueryAsync(token);return Results.Ok();
    }
    catch{return Results.StatusCode(503);}
});
var api=app.MapGroup("/api/inventory/stores/{store:guid}");
api.MapGet("/stock",async(Guid store,HttpContext http,SqlStockReservationRepository repo,CancellationToken token)=>Results.Ok(new{data=await repo.GetStockAsync(InventoryActor.From(http.User),store,token:token)})).RequireAuthorization("inventory.read");
api.MapGet("/ledger",async(Guid store,long? after,int? take,HttpContext http,SqlStockReservationRepository repo,CancellationToken token)=>Results.Ok(new{data=await repo.GetLedgerAsync(InventoryActor.From(http.User),store,after??0,take??100,token)})).RequireAuthorization("inventory.read");
api.MapPost("/receipts",async(Guid store,ReceiptInput input,HttpContext http,SqlStockReservationRepository repo,CancellationToken token)=>{await repo.ReceiveAsync(InventoryActor.From(http.User),store,input,token);return Results.Ok();}).RequireAuthorization("inventory.write");
api.MapGet("/reservations/{order:guid}",async(Guid store,Guid order,HttpContext http,SqlStockReservationRepository repo,CancellationToken token)=>Results.Ok(new{data=await repo.GetReservationAsync(InventoryActor.From(http.User),store,order,token)})).RequireAuthorization("inventory.read");
// Internal operations additionally require private routing and explicitly enabled service credentials.
if(builder.Configuration.GetValue<bool>("Inventory:InternalHttpEnabled"))
{
    api.MapPost("/reservations",async(Guid store,ReserveInput input,HttpContext http,SqlStockReservationRepository repo,CancellationToken token)=>
    {
        if(input.StoreId!=store)throw new InventoryFault(400,"store_mismatch");var actor=InventoryActor.From(http.User);
        await repo.ReserveRecipesAsync(actor,input,token);return Results.Ok(new{data=await repo.GetReservationAsync(actor,store,input.OrderId,token)});
    }).RequireAuthorization("inventory.reserve");
    api.MapPost("/reservations/{order:guid}/commit",async(Guid store,Guid order,HttpContext http,SqlStockReservationRepository repo,CancellationToken token)=>Results.Ok(new{changed=await repo.TransitionAsync(InventoryActor.From(http.User),store,order,true,token)})).RequireAuthorization("inventory.commit");
    api.MapPost("/reservations/{order:guid}/release",async(Guid store,Guid order,HttpContext http,SqlStockReservationRepository repo,CancellationToken token)=>Results.Ok(new{changed=await repo.TransitionAsync(InventoryActor.From(http.User),store,order,false,token)})).RequireAuthorization("inventory.release");
}
app.MapReportingSourceExport("inventory", "/api/inventory", () => Connection(app.Configuration), new HashSet<string> { "InventoryReceived.v1", "InventoryCommitted", "InventoryReleased", "InventoryExpired", "InventoryReserved" }, (page, token) => InventoryReportingExport.EnrichAsync(Connection(app.Configuration), page, token), take: 10);
app.Run();
public partial class Program;
