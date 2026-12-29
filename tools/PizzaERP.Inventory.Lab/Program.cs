using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Confluent.Kafka;
using Microsoft.Data.SqlClient;
using Microsoft.IdentityModel.Tokens;
using PizzaERP.Inventory.Application;
using PizzaERP.Inventory.Infrastructure;
using PizzaERP.Messaging.Kafka;
if(args.Length==0)throw new ArgumentException("Commands: init, seed, reserve, inspect, expire, dispatch, authority, drop.");
string Option(string name,string? fallback=null){var i=Array.IndexOf(args,"--"+name);return i>=0&&i+1<args.Length?args[i+1]:fallback??throw new ArgumentException("Missing --"+name);}
string Database(){var name=Option("database");if(!Regex.IsMatch(name,"^PizzaERP_InventoryLab_[A-Za-z0-9_]{1,60}$"))throw new ArgumentException("Only InventoryLab databases accepted.");return name;}
string Connection(string? name=null)=>new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PIZZA_LAB_SQL")??"Server=localhost;Integrated Security=true;TrustServerCertificate=true"){InitialCatalog=name??Database()}.ConnectionString;
Guid Tenant()=>Guid.Parse(Option("tenant"));Guid Store()=>Guid.Parse(Option("store"));
InventoryActor Owner()=>new(Tenant(),true,new HashSet<int>());
void Print(object value)=>Console.WriteLine(JsonSerializer.Serialize(value,new JsonSerializerOptions(IntegrationMessage.Json){WriteIndented=true}));
using var shutdown=new CancellationTokenSource();Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;shutdown.Cancel();};
switch(args[0])
{
    case "authority":
    {
        // Loopback-only disposable issuer. Production API authentication is unchanged; never trust this issuer outside the lab.
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = Guid.NewGuid().ToString("N") };
        var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = key.KeyId });
        const string issuer = "http://127.0.0.1:5495";
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls(issuer);
        var app = builder.Build();
        app.MapGet("/.well-known/openid-configuration", () => new { issuer, jwks_uri = issuer + "/jwks" });
        app.MapGet("/jwks", () => new { keys = new[] { new { kty = jwk.Kty, kid = key.KeyId, use = "sig", alg = "RS256", n = jwk.N, e = jwk.E } } });
        app.MapGet("/token", (HttpContext http) =>
        {
            var query = http.Request.Query;
            if (!Guid.TryParse(query["tenant"], out var tenant) || tenant == Guid.Empty) return Results.BadRequest("tenant GUID required");
            var claims = new List<Claim> { new("sub", Guid.NewGuid().ToString()), new("tenant", tenant.ToString()), new("tenant_host", "domino.localhost"),
                new("scope", query["scope"].FirstOrDefault() ?? "inventory"), new("all_stores", query["allStores"].FirstOrDefault() ?? "true") };
            foreach (var permission in (query["permissions"].FirstOrDefault() ?? "inventory.read,inventory.write,inventory.reserve,inventory.commit,inventory.release").Split(',')) claims.Add(new("permission", permission));
            foreach (var number in (query["stores"].FirstOrDefault() ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)) claims.Add(new("store", number));
            var token = new JwtSecurityToken(issuer, query["audience"].FirstOrDefault() ?? "pizza-inventory", claims, DateTime.UtcNow.AddSeconds(-1), DateTime.UtcNow.AddMinutes(5), new(key, SecurityAlgorithms.RsaSha256));
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new { access_token = new JwtSecurityTokenHandler().WriteToken(token), token_type = "Bearer", expires_in = 300 });
        });
        await app.RunAsync(shutdown.Token); break;
    }
    case "init":
    case "drop":
    {
        var database=Database();await using var c=new SqlConnection(Connection("master"));await c.OpenAsync();
        await using var cmd=new SqlCommand(args[0]=="init"?$"CREATE DATABASE [{database}]":$"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]",c);await cmd.ExecuteNonQueryAsync();
        if(args[0]=="init")await InventoryDatabase.InitializeAsync(Connection(),database);Print(new{command=args[0],database});break;
    }
    case "seed":
    {
        var messages=new MessageStore(Connection());var tenant=Tenant();var store=Store();var rv=Guid.Parse(Option("recipe"));
        await messages.ProcessAsync("lab.store",IntegrationMessage.Create("StoreUpdated.v1",tenant,store,1,new{store=new{id=store,tenantId=tenant,storeNumber=7,version=1}}),new StoreScopeProjection().HandleAsync);
        await messages.ProcessAsync("lab.recipe",IntegrationMessage.Create("RecipePublished.v1",tenant,Guid.Parse("00000000-0000-0000-0000-000000000001"),1,new RecipeSnapshot(1,1,rv,false,[new(1,2,"g")])),new RecipeProjection().HandleAsync);
        await new SqlStockReservationRepository(messages).ReceiveAsync(Owner(),store,new(store,1,100,"g"));Print(new{tenant,store,variantId=1,recipeVersion=rv,onHand=100});break;
    }
    case "reserve":
    {
        var repo=new SqlStockReservationRepository(new(Connection()));var request=new ReserveInput(Store(),Guid.Parse(Option("order")),DateTimeOffset.Parse(Option("expires")),[new(1,Guid.Parse(Option("recipe")),int.Parse(Option("quantity","1")))]);
        await repo.ReserveRecipesAsync(Owner(),request,shutdown.Token);Print(await repo.GetReservationAsync(Owner(),Store(),request.OrderId));break;
    }
    case "inspect":
    {
        var repo=new SqlStockReservationRepository(new(Connection()));Print(new{stock=await repo.GetStockAsync(Owner(),Store()),ledger=await repo.GetLedgerAsync(Owner(),Store())});break;
    }
    case "expire": Print(new{expired=await new SqlStockReservationRepository(new(Connection())).ExpireBatchAsync()});break;
    case "dispatch":
    {
        using var producer=KafkaClients.Producer(new(){BootstrapServers=Environment.GetEnvironmentVariable("PIZZA_TEST_KAFKA")??"localhost:19092"});
        var builder=Host.CreateApplicationBuilder();builder.Services.AddSingleton(new MessageStore(Connection()));builder.Services.AddSingleton<IProducer<string,string>>(producer);builder.Services.AddHostedService<OutboxDispatcher>();await builder.Build().RunAsync(shutdown.Token);break;
    }
    default:throw new ArgumentException("Unknown lab command.");
}
