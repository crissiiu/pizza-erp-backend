extern alias IdentityService;
extern alias CatalogService;
extern alias LegacyService;
extern alias StoreService;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PizzaERP.Catalog.Infrastructure;
using PizzaERP.Identity.Api;
using PizzaERP.Identity.Infrastructure.Saas;
using Xunit;

public sealed class ExtractionTests : IAsyncLifetime
{
    private readonly string suffix = Guid.NewGuid().ToString("N");
    private readonly Guid tenant = Guid.NewGuid();
    private readonly Guid otherTenant = Guid.NewGuid();
    private readonly Guid actor = Guid.NewGuid();
    private const string Password = "Extraction-Test-Pass123!";
    private const string ClientSecret = "test-only-confidential-bff-secret-123456";
    private WebApplicationFactory<IdentityService::Program> identity = null!;
    private WebApplicationFactory<CatalogService::Program> catalog = null!;
    private readonly List<string> extraDatabases = [];
    private readonly List<string> extraLogins = [];
    private readonly ManualTimeProvider clock = new();
    private string Connection(string name) => new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PIZZA_TEST_SQL") ?? "Server=localhost;Integrated Security=true;TrustServerCertificate=true") { InitialCatalog = name }.ConnectionString;
    private string IdentityDb => "PizzaERP_ExtractionTest_Identity_" + suffix;
    private string CatalogDb => "PizzaERP_ExtractionTest_Catalog_" + suffix;
    public async Task InitializeAsync()
    {
        await using (var connection = new SqlConnection(Connection("master")))
        {
            await connection.OpenAsync();
            foreach (var name in new[] { IdentityDb, CatalogDb }) { await using var command = new SqlCommand($"CREATE DATABASE [{name}]", connection); await command.ExecuteNonQueryAsync(); }
        }
        identity = new WebApplicationFactory<IdentityService::Program>().WithWebHostBuilder(b => b.UseEnvironment("Development").ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:SaasControl"] = Connection(IdentityDb), ["Saas:AllowHttpDevelopment"] = "true", ["Saas:PlatformHost"] = "platform.localhost",
            ["Oidc:Issuer"] = "http://identity.localhost/", ["Oidc:BffSecret"] = ClientSecret,
            ["Oidc:BffRedirectUris:0"] = "http://domino.localhost:3000/api/bff/callback", ["Oidc:BffRedirectUris:1"] = "http://other.localhost:3000/api/bff/callback"
        })));
        using (var scope = identity.Services.CreateScope())
        {
            Assert.Equal("Development", identity.Services.GetRequiredService<Microsoft.Extensions.Hosting.IHostEnvironment>().EnvironmentName);
            Assert.Equal("true", identity.Services.GetRequiredService<IConfiguration>()["Saas:AllowHttpDevelopment"]);
            Assert.True(identity.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<OpenIddict.Server.AspNetCore.OpenIddictServerAspNetCoreOptions>>().Value.DisableTransportSecurityRequirement, "Development HTTP OIDC option was not applied.");
            var db = scope.ServiceProvider.GetRequiredService<SaasDbContext>();
            // EF EnsureCreated sees our empty database and creates Identity + OpenIddict together.
            await db.Database.EnsureCreatedAsync();
            var user = new SaasUser { Id = actor, UserName = "owner@test.local", Email = "owner@test.local", EmailConfirmed = true };
            var created = await scope.ServiceProvider.GetRequiredService<UserManager<SaasUser>>().CreateAsync(user, Password);
            Assert.True(created.Succeeded, string.Join(',', created.Errors.Select(e => e.Description)));
            db.Tenants.AddRange(new Tenant { Id = tenant, Slug = "domino", Name = "Domino", ConnectionName = "Catalog" }, new Tenant { Id = otherTenant, Slug = "other", Name = "Other", ConnectionName = "Catalog" });
            db.Domains.AddRange(new TenantDomain { Host = "domino.localhost", TenantId = tenant }, new TenantDomain { Host = "other.localhost", TenantId = otherTenant });
            db.Memberships.Add(new Membership { TenantId = tenant, UserId = actor, Role = "owner", AllStores = true });
            await db.SaveChangesAsync();
            await OidcBootstrap.RegisterClientAsync(scope.ServiceProvider, identity.Services.GetRequiredService<IConfiguration>());
        }
        await CatalogSchema.InitializeAsync(Connection(CatalogDb), CatalogDb, tenant);
        catalog = new WebApplicationFactory<CatalogService::Program>().WithWebHostBuilder(b => b.UseEnvironment("Development")
            .ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Catalog"] = Connection(CatalogDb), ["Catalog:WriterEnabled"] = "true", ["Authentication:Authority"] = "http://identity.localhost/", ["Authentication:AllowHttpDevelopment"] = "true" }))
            .ConfigureServices(s => { s.AddSingleton<TimeProvider>(clock); s.Configure<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>("Bearer", o => o.BackchannelHttpHandler = identity.Server.CreateHandler()); }));
    }
    private HttpClient IdentityClient() => identity.CreateClient(new() { BaseAddress = new Uri("http://identity.localhost"), AllowAutoRedirect = false, HandleCookies = false });
    private async Task<JsonElement> LoginAsync(string? challenge = null, string recoveryCode = "", string email = "owner@test.local", bool storeScope = false)
    {
        using var client = IdentityClient();
        var verifier = new string('a', 64);
        challenge ??= Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var authorize = $"/connect/authorize?client_id=pizza-bff&response_type=code&scope=openid%20profile%20offline_access%20catalog%20identity{(storeScope ? "%20store" : "")}&redirect_uri={Uri.EscapeDataString("http://domino.localhost:3000/api/bff/callback")}&tenant={tenant}&state=test-state&nonce=test-nonce&code_challenge={challenge}&code_challenge_method=S256";
        var initial = await client.GetAsync(authorize);
        Assert.True(initial.StatusCode == HttpStatusCode.Redirect, $"Initial authorize: {initial.StatusCode} {await initial.Content.ReadAsStringAsync()}");
        var loginUrl = initial.Headers.Location!.ToString();
        var form = await client.GetAsync(loginUrl);
        var csrfCookie = string.Join("; ", form.Headers.GetValues("Set-Cookie").Select(v => v.Split(';')[0]));
        var html = await form.Content.ReadAsStringAsync();
        var csrf = WebUtility.HtmlDecode(Regex.Match(html, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value);
        using var post = new HttpRequestMessage(HttpMethod.Post, loginUrl) { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = csrf, ["returnUrl"] = authorize, ["email"] = email, ["password"] = Password, ["recoveryCode"] = recoveryCode }) };
        post.Headers.Add("Cookie", csrfCookie);
        var signedIn = await client.SendAsync(post);
        Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        using var next = new HttpRequestMessage(HttpMethod.Get, authorize);
        next.Headers.Add("Cookie", string.Join("; ", signedIn.Headers.GetValues("Set-Cookie").Select(v => v.Split(';')[0])));
        var codeResponse = await client.SendAsync(next);
        Assert.Equal(HttpStatusCode.Redirect, codeResponse.StatusCode);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(codeResponse.Headers.Location!.Query);
        Assert.True(query.ContainsKey("code"), await codeResponse.Content.ReadAsStringAsync());
        var tokenResponse = await client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["client_id"] = "pizza-bff", ["client_secret"] = ClientSecret, ["redirect_uri"] = "http://domino.localhost:3000/api/bff/callback", ["code"] = query["code"]!, ["code_verifier"] = verifier }));
        Assert.True(tokenResponse.IsSuccessStatusCode, await tokenResponse.Content.ReadAsStringAsync());
        return (await tokenResponse.Content.ReadFromJsonAsync<JsonElement>()).Clone();
    }
    [Fact]
    public async Task OidcDiscoveryCodePkceRefreshAndDisabledMembership()
    {
        using var client = IdentityClient();
        client.DefaultRequestHeaders.Add("X-Forwarded-Host", "attacker.example");
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        var discoveryResponse = await client.GetAsync("/.well-known/openid-configuration");
        Assert.True(discoveryResponse.IsSuccessStatusCode, $"Discovery: {await discoveryResponse.Content.ReadAsStringAsync()}");
        var discovery = await discoveryResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("http://identity.localhost/", discovery.GetProperty("issuer").GetString());
        var tokens = await LoginAsync();
        Assert.True(tokens.TryGetProperty("refresh_token", out var refresh));
        var body = new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["client_id"] = "pizza-bff", ["client_secret"] = ClientSecret, ["refresh_token"] = refresh.GetString()! };
        var renewed = await client.PostAsync("/connect/token", new FormUrlEncodedContent(body));
        Assert.True(renewed.IsSuccessStatusCode, await renewed.Content.ReadAsStringAsync());
        var rotated = await renewed.Content.ReadFromJsonAsync<JsonElement>();
        using (var scope = identity.Services.CreateScope()) await scope.ServiceProvider.GetRequiredService<SaasDbContext>().Memberships.Where(m => m.UserId == actor).ExecuteUpdateAsync(m => m.SetProperty(x => x.IsActive, false));
        body["refresh_token"] = rotated.GetProperty("refresh_token").GetString()!;
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/connect/token", new FormUrlEncodedContent(body))).StatusCode);
    }
    [Fact]
    public async Task CatalogCrudQuoteIsolationAndAtomicOutbox()
    {
        var tokens = await LoginAsync();
        using var client = catalog.CreateClient(new() { BaseAddress = new Uri("http://domino.localhost"), HandleCookies = false });
        var jwt = catalog.Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>>().Get("Bearer");
        Assert.Equal("http://identity.localhost/", jwt.Authority);
        var discovered = await jwt.ConfigurationManager!.GetConfigurationAsync(CancellationToken.None);
        Assert.Equal("http://identity.localhost/", discovered.Issuer);
        client.DefaultRequestHeaders.Authorization = new("Bearer", tokens.GetProperty("access_token").GetString());
        await using (var connection = new SqlConnection(Connection(CatalogDb)))
        {
            await connection.OpenAsync();
            await using var command = new SqlCommand("EXEC sys.sp_set_session_context @key=N'TenantId',@value=@tenant; INSERT Catalog.Ingredients(IngredientId,IngredientCode,IngredientName,UnitOfMeasure) VALUES(1,'FLOUR',N'Flour','kg');", connection);
            command.Parameters.AddWithValue("@tenant", tenant); await command.ExecuteNonQueryAsync();
        }
        var created = await client.PostAsJsonAsync("/api/catalog/products", new { productCode = "PZ_TEST", productName = "Test pizza", categoryId = 1, isKitchenItem = true, isActive = true, variants = new[] { new { skuCode = "PZ_TEST_M", unitPrice = 99000, isActive = true, ingredients = new[] { new { ingredientId = 1, quantityRequired = 1.25 } } } } });
        Assert.True(created.IsSuccessStatusCode, $"Catalog create: {created.StatusCode} {created.Headers.WwwAuthenticate} {await created.Content.ReadAsStringAsync()}");
        var product = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
        var variant = product.GetProperty("variants")[0].GetProperty("variantId").GetInt32();
        var quoteResponse = await client.PostAsJsonAsync("/api/catalog/quotes", new { items = new[] { new { variantId = variant, quantity = 2, unitPrice = 1 } }, total = 2 });
        Assert.True(quoteResponse.IsSuccessStatusCode, await quoteResponse.Content.ReadAsStringAsync());
        var quote = (await quoteResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
        Assert.Equal(198000m, quote.GetProperty("total").GetDecimal());
        var id = product.GetProperty("productId").GetInt32();
        var quotePath = "/api/catalog/quotes/" + quote.GetProperty("id").GetString();
        var updateBody = new { productCode = "PZ_TEST", productName = "Updated pizza", categoryId = 1, isKitchenItem = true, isActive = true,
            variants = new[] { new { variantId = variant, skuCode = "PZ_TEST_M", unitPrice = 100000, isActive = true, ingredients = new[] { new { ingredientId = 1, quantityRequired = 1.25 } } } } };
        using var update = new HttpRequestMessage(HttpMethod.Put, $"/api/catalog/products/{id}") { Content = JsonContent.Create(updateBody) };
        update.Headers.TryAddWithoutValidation("If-Match", created.Headers.ETag!.ToString());
        var updated = await client.SendAsync(update); Assert.True(updated.IsSuccessStatusCode, await updated.Content.ReadAsStringAsync());
        var frozen = await client.GetFromJsonAsync<JsonElement>(quotePath); Assert.Equal(198000m, frozen.GetProperty("data").GetProperty("total").GetDecimal());
        using var stale = new HttpRequestMessage(HttpMethod.Put, $"/api/catalog/products/{id}") { Content = JsonContent.Create(updateBody) };
        stale.Headers.TryAddWithoutValidation("If-Match", created.Headers.ETag.ToString());
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await client.SendAsync(stale)).StatusCode);
        using (var scope = identity.Services.CreateScope())
        {
            var other = new SaasUser { Id = Guid.NewGuid(), Email = "reader@test.local", UserName = "reader@test.local", EmailConfirmed = true };
            Assert.True((await scope.ServiceProvider.GetRequiredService<UserManager<SaasUser>>().CreateAsync(other, Password)).Succeeded);
            var db = scope.ServiceProvider.GetRequiredService<SaasDbContext>(); db.Memberships.Add(new Membership { TenantId = tenant, UserId = other.Id, Role = "reader" }); await db.SaveChangesAsync();
        }
        var otherTokens = await LoginAsync(email: "reader@test.local");
        using var otherClient = catalog.CreateClient(new() { BaseAddress = new Uri("http://domino.localhost"), HandleCookies = false });
        otherClient.DefaultRequestHeaders.Authorization = new("Bearer", otherTokens.GetProperty("access_token").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await otherClient.GetAsync(quotePath)).StatusCode);
        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(quotePath)).StatusCode);
        using var deletion = new HttpRequestMessage(HttpMethod.Delete, $"/api/catalog/products/{id}");
        deletion.Headers.TryAddWithoutValidation("If-Match", updated.Headers.ETag!.ToString());
        Assert.True((await client.SendAsync(deletion)).IsSuccessStatusCode);
        var cross = new HttpRequestMessage(HttpMethod.Get, "/api/catalog/products/offset"); cross.Headers.Host = "other.localhost";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(cross)).StatusCode);
        await using var verify = new SqlConnection(Connection(CatalogDb)); await verify.OpenAsync();
        await using var check = new SqlCommand("EXEC sys.sp_set_session_context @key=N'TenantId',@value=@tenant; SELECT COUNT(*) FROM Catalog.Outbox", verify); check.Parameters.AddWithValue("@tenant", tenant);
        Assert.True(Convert.ToInt32(await check.ExecuteScalarAsync()) >= 3);
    }
    [Fact]
    public async Task CatalogDispatcherUsesTenantSessionAndPublishesOrderedStableEnvelopes()
    {
        var bootstrap=Environment.GetEnvironmentVariable("PIZZA_TEST_KAFKA")??"localhost:19092";
        var topic="pizza.catalog.dispatch.test."+Guid.NewGuid().ToString("N");
        using var admin=new Confluent.Kafka.AdminClientBuilder(new Confluent.Kafka.AdminClientConfig{BootstrapServers=bootstrap}).Build();
        await admin.CreateTopicsAsync([new Confluent.Kafka.Admin.TopicSpecification{Name=topic,NumPartitions=3,ReplicationFactor=1}]);
        try
        {
            await using(var c=new SqlConnection(Connection(CatalogDb)))
            {
                await c.OpenAsync();
                foreach(var t in new[]{tenant,otherTenant})
                {
                    await using var cmd=new SqlCommand("""
                        EXEC sys.sp_set_session_context @key=N'TenantId',@value=@tenant;
                        INSERT Catalog.Outbox(TenantId,EventType,AggregateId,AggregateVersion,Payload)
                        VALUES(@tenant,'ProductPublished.v1',10,0x0000000000000001,
                        '{"productId":10,"productCode":"TEST","productName":"Test","categoryId":1,"productVersion":"0x01","isActive":true,"isDeleted":false}');
                        INSERT Catalog.Outbox(TenantId,EventType,AggregateId,AggregateVersion,Payload)
                        VALUES(@tenant,'PriceChanged.v1',10,0x0000000000000001,
                        '{"productId":10,"variantId":1,"unitPrice":99000,"currency":"VND","isActive":true,"isDeleted":false}');
                        """,c);
                    cmd.Parameters.AddWithValue("@tenant",t);await cmd.ExecuteNonQueryAsync();
                }
            }
            using var producer=PizzaERP.Messaging.Kafka.KafkaClients.Producer(new Confluent.Kafka.ProducerConfig{BootstrapServers=bootstrap});
            var dispatcher=new CatalogOutboxDispatcher(new(Connection(CatalogDb),[tenant],topic),producer,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<CatalogOutboxDispatcher>.Instance);
            Assert.True(await dispatcher.DispatchOneAsync(tenant,default));
            Assert.True(await dispatcher.DispatchOneAsync(tenant,default));
            Assert.False(await dispatcher.DispatchOneAsync(tenant,default));
            await Assert.ThrowsAsync<ArgumentException>(()=>dispatcher.DispatchOneAsync(otherTenant,default));
            using var consumer=PizzaERP.Messaging.Kafka.KafkaClients.Consumer(new Confluent.Kafka.ConsumerConfig{BootstrapServers=bootstrap,GroupId=topic});
            consumer.Subscribe(topic);using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var first=consumer.Consume(timeout.Token);var second=consumer.Consume(timeout.Token);
            var a=JsonSerializer.Deserialize<PizzaERP.Messaging.Kafka.IntegrationMessage>(first.Message.Value,PizzaERP.Messaging.Kafka.IntegrationMessage.Json)!;
            var b=JsonSerializer.Deserialize<PizzaERP.Messaging.Kafka.IntegrationMessage>(second.Message.Value,PizzaERP.Messaging.Kafka.IntegrationMessage.Json)!;
            a.Validate();b.Validate();Assert.Equal(tenant,a.TenantId);Assert.Equal(tenant,b.TenantId);
            Assert.Equal(first.Partition,second.Partition);Assert.Equal(a.Key,first.Message.Key);Assert.Equal(a.Key,b.Key);
            Assert.True(a.AggregateVersion<b.AggregateVersion);Assert.NotEqual(a.MessageId,b.MessageId);
            consumer.Close();
            await using var verify=new SqlConnection(Connection(CatalogDb));await verify.OpenAsync();
            await using var check=new SqlCommand("EXEC sys.sp_set_session_context @key=N'TenantId',@value=@tenant;SELECT COUNT(*) FROM Catalog.Outbox WHERE SentAt IS NULL",verify);
            check.Parameters.AddWithValue("@tenant",otherTenant);Assert.Equal(2,Convert.ToInt32(await check.ExecuteScalarAsync()));
        }
        finally{await admin.DeleteTopicsAsync([topic]);}
    }

    [Fact]
    public async Task ExistingSigningKeyServesValidTokensWhileIdentityIsUnavailable()
    {
        var tokens = await LoginAsync();
        using var client = catalog.CreateClient(new() { BaseAddress = new Uri("http://domino.localhost"), HandleCookies = false });
        client.DefaultRequestHeaders.Authorization = new("Bearer", tokens.GetProperty("access_token").GetString());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/catalog/products/offset")).StatusCode);
        identity.Dispose();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/catalog/products/offset")).StatusCode);
    }
    [Fact]
    public async Task LegacyStoreWriterAcceptsOidcAndKeepsTenantIsolation()
    {
        await using (var connection = new SqlConnection(Connection(CatalogDb)))
        {
            await connection.OpenAsync();
            await using (var schema = new SqlCommand("CREATE SCHEMA Auth", connection)) await schema.ExecuteNonQueryAsync();
            await using (var table = new SqlCommand("""
                CREATE TABLE Auth.Stores(StoreId int IDENTITY PRIMARY KEY,TenantId uniqueidentifier NOT NULL DEFAULT CONVERT(uniqueidentifier,SESSION_CONTEXT(N'TenantId')),
                 StoreCode varchar(20) NOT NULL,StoreName nvarchar(150) NOT NULL,Address nvarchar(255) NOT NULL,Phone varchar(20) NULL,IsActive bit NOT NULL DEFAULT 1);
                """, connection)) await table.ExecuteNonQueryAsync();
            await using var policy = new SqlCommand("ALTER SECURITY POLICY Security.TenantPolicy ADD FILTER PREDICATE Security.TenantAccess(TenantId) ON Auth.Stores,ADD BLOCK PREDICATE Security.TenantAccess(TenantId) ON Auth.Stores AFTER INSERT,ADD BLOCK PREDICATE Security.TenantAccess(TenantId) ON Auth.Stores AFTER UPDATE", connection);
            await policy.ExecuteNonQueryAsync();
        }
        var tokens = await LoginAsync();
        using var legacy = new WebApplicationFactory<LegacyService::Program>().WithWebHostBuilder(b => b.UseEnvironment("Development")
            .ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SaasControl"] = Connection(IdentityDb), ["ConnectionStrings:PizzaERP"] = Connection(CatalogDb), ["Saas:AllowHttpDevelopment"] = "true", ["Authentication:Authority"] = "http://identity.localhost/", ["Authentication:AllowHttpDevelopment"] = "true", ["Catalog:WriterEnabled"] = "false" }))
            .ConfigureServices(s => s.Configure<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>("Bearer", o => o.BackchannelHttpHandler = identity.Server.CreateHandler())));
        using var client = legacy.CreateClient(new() { BaseAddress = new Uri("http://domino.localhost"), HandleCookies = false });
        client.DefaultRequestHeaders.Authorization = new("Bearer", tokens.GetProperty("access_token").GetString());
        var created = await client.PostAsJsonAsync("/api/tenant/stores", new { storeCode = "STORE_TEST", storeName = "Legacy store", address = "Test address" });
        Assert.True(created.IsSuccessStatusCode, $"Legacy adapter {created.StatusCode}: {await created.Content.ReadAsStringAsync()}");
        var list = await client.GetFromJsonAsync<JsonElement>("/api/tenant/stores");
        Assert.Single(list.GetProperty("data").EnumerateArray());
        using var forged = new HttpRequestMessage(HttpMethod.Get, "/api/tenant/stores"); forged.Headers.Host = "other.localhost";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(forged)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/catalog/categories", new { categoryCode = "NO", categoryName = "Disabled writer", isActive = true })).StatusCode);
        legacy.Services.GetRequiredService<IConfiguration>()["Store:WriterEnabled"] = "false";
        var disabled = await client.PostAsJsonAsync("/api/tenant/stores", new { storeCode = "BLOCKED", storeName = "Blocked writer", address = "Test address" });
        Assert.Equal(HttpStatusCode.Conflict, disabled.StatusCode);
        Assert.Contains("store_writer_disabled", await disabled.Content.ReadAsStringAsync());
        Assert.Single((await client.GetFromJsonAsync<JsonElement>("/api/tenant/stores")).GetProperty("data").EnumerateArray());
    }
    [Fact]
    public async Task CatalogFlowsThroughGatewayWithDownstreamTokenValidation()
    {
        var tokens = await LoginAsync();
        using var downstream = catalog.CreateClient(new() { BaseAddress = new Uri("http://domino.localhost"), HandleCookies = false });
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        await using var bridge = builder.Build();
        bridge.Map("/api/{**rest}", async context =>
        {
            using var message = new HttpRequestMessage(new HttpMethod(context.Request.Method), context.Request.Path + context.Request.QueryString);
            foreach (var header in context.Request.Headers) message.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            using var response = await downstream.SendAsync(message);
            context.Response.StatusCode = (int)response.StatusCode;
            await context.Response.WriteAsync(await response.Content.ReadAsStringAsync());
        });
        await bridge.StartAsync();
        var address = bridge.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var gateway = new WebApplicationFactory<PizzaERP.ApiGateway.Program>().WithWebHostBuilder(b => b.UseEnvironment("Development")
            .ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            { ["ReverseProxy:Clusters:catalog:Destinations:primary:Address"] = address, ["ReverseProxy:Routes:catalog:AuthorizationPolicy"] = "catalog", ["Authentication:Authority"] = "http://identity.localhost/", ["Authentication:AllowHttpDevelopment"] = "true" }))
            .ConfigureServices(s => s.Configure<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>("Bearer", o => o.BackchannelHttpHandler = identity.Server.CreateHandler())));
        using var client = gateway.CreateClient(new() { BaseAddress = new Uri("http://domino.localhost"), HandleCookies = false });
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/catalog/products/offset")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", tokens.GetProperty("access_token").GetString());
        var result = await client.GetAsync("/api/catalog/products/offset");
        Assert.True(result.IsSuccessStatusCode, $"Gateway {result.StatusCode}: {await result.Content.ReadAsStringAsync()}");
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/internal/secrets")).StatusCode);
        await bridge.StopAsync();
    }
    [Fact]
    public async Task ReaderCannotWriteAndDisabledUserCannotRefresh()
    {
        using (var scope = identity.Services.CreateScope()) await scope.ServiceProvider.GetRequiredService<SaasDbContext>().Memberships.Where(m => m.UserId == actor).ExecuteUpdateAsync(m => m.SetProperty(x => x.Role, "reader"));
        var tokens = await LoginAsync();
        using var client = catalog.CreateClient(new() { BaseAddress = new Uri("http://domino.localhost"), HandleCookies = false });
        client.DefaultRequestHeaders.Authorization = new("Bearer", tokens.GetProperty("access_token").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/catalog/categories", new { categoryCode = "NEW", categoryName = "New", isActive = true })).StatusCode);
        using (var scope = identity.Services.CreateScope()) await scope.ServiceProvider.GetRequiredService<SaasDbContext>().Users.Where(u => u.Id == actor).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false));
        using var protocol = IdentityClient();
        var denied = await protocol.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["client_id"] = "pizza-bff", ["client_secret"] = ClientSecret, ["refresh_token"] = tokens.GetProperty("refresh_token").GetString()! }));
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
    }
    [Fact]
    public async Task MfaRecoveryCodeFlowsThroughOidcAndLogoutRevokesRefresh()
    {
        string code;
        using (var scope = identity.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<SaasUser>>();
            var user = (await users.FindByIdAsync(actor.ToString()))!;
            Assert.True((await users.SetTwoFactorEnabledAsync(user, true)).Succeeded);
            code = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 2))!.First();
        }
        var tokens = await LoginAsync(recoveryCode: code);
        using var client = IdentityClient();
        using var logout = new HttpRequestMessage(HttpMethod.Post, "http://domino.localhost/api/auth/logout") { Content = JsonContent.Create(new { }) };
        logout.Headers.Authorization = new("Bearer", tokens.GetProperty("access_token").GetString());
        var result = await client.SendAsync(logout);
        Assert.True(result.IsSuccessStatusCode, $"Logout {result.StatusCode}: {await result.Content.ReadAsStringAsync()}");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["client_id"] = "pizza-bff", ["client_secret"] = ClientSecret, ["refresh_token"] = tokens.GetProperty("refresh_token").GetString()! }))).StatusCode);
    }
    [Fact]
    public async Task SqlApplicationPrincipalCannotReadIdentityDatabaseOrOtherTenant()
    {
        await using var connection = new SqlConnection(Connection(CatalogDb)); await connection.OpenAsync();
        await using (var setup = new SqlCommand("CREATE USER extraction_app WITHOUT LOGIN; GRANT SELECT,INSERT,UPDATE,DELETE,EXECUTE ON SCHEMA::Catalog TO extraction_app; GRANT VIEW DEFINITION TO extraction_app", connection)) await setup.ExecuteNonQueryAsync();
        await using (var query = new SqlCommand("EXEC sys.sp_set_session_context @key=N'TenantId',@value=@tenant; EXECUTE AS USER='extraction_app'; SELECT COUNT(*) FROM Catalog.Categories; REVERT", connection))
        { query.Parameters.AddWithValue("@tenant", otherTenant); Assert.Equal(0, Convert.ToInt32(await query.ExecuteScalarAsync())); }
        await using var cross = new SqlCommand($"EXECUTE AS USER='extraction_app'; SELECT COUNT(*) FROM [{IdentityDb}].Saas.AspNetUsers; REVERT", connection);
        await Assert.ThrowsAsync<SqlException>(() => cross.ExecuteScalarAsync());
    }
    [Fact]
    public async Task BackfillRetainsIdsAndReconcilesBeforeCommitting()
    {
        var destination = "PizzaERP_ExtractionTest_Copy_" + suffix;
        extraDatabases.Add(destination);
        await using (var c = new SqlConnection(Connection("master"))) { await c.OpenAsync(); await using var command = new SqlCommand($"CREATE DATABASE [{destination}]", c); await command.ExecuteNonQueryAsync(); }
        await CatalogSchema.InitializeAsync(Connection(destination), destination, tenant);
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PizzaERP.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        var report = Path.Combine(root!.FullName, ".local", $"reconciliation-test-{suffix}.json");
        var process = new System.Diagnostics.ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = root.FullName };
        foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(root.FullName, "tools", "Copy-ExtractionData.ps1"), "-Service", "Catalog", "-ExpectedTargetDatabase", destination, "-TenantId", tenant.ToString(), "-SourceWriterStopped", "-ReportPath", report }) process.ArgumentList.Add(argument);
        process.Environment["EXTRACTION_SOURCE_CONNECTION"] = Connection(CatalogDb);
        process.Environment["EXTRACTION_TARGET_CONNECTION"] = Connection(destination);
        using var child = System.Diagnostics.Process.Start(process)!;
        var stdout = child.StandardOutput.ReadToEndAsync(); var stderr = child.StandardError.ReadToEndAsync();
        await child.WaitForExitAsync();
        if (child.ExitCode != 0) Assert.Fail(await stdout.WaitAsync(TimeSpan.FromSeconds(5)) + await stderr.WaitAsync(TimeSpan.FromSeconds(5)));
        using var data = JsonDocument.Parse(await File.ReadAllTextAsync(report));
        Assert.Equal(6, data.RootElement.GetProperty("tables").GetArrayLength());
        foreach (var table in data.RootElement.GetProperty("tables").EnumerateArray()) Assert.Equal(table.GetProperty("sourceCount").GetInt32(), table.GetProperty("targetCount").GetInt32());
        File.Delete(report);
    }
    [SqlLoginsFact]
    public async Task InitializerCreatesRestrictedServiceLogins()
    {
        var prefix = "PizzaERP_ExtractionTest_" + suffix[..12];
        foreach (var service in new[] { "Identity", "Catalog" }) { extraDatabases.Add(prefix + "_" + service); extraLogins.Add(prefix + "_" + service + "_app"); }
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PizzaERP.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        var info = new SqlConnectionStringBuilder(Connection("master"));
        var start = new System.Diagnostics.ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = root!.FullName };
        foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(root.FullName, "tools", "Initialize-ExtractionDatabases.ps1"), "-Server", info.DataSource, "-Prefix", prefix, "-BootstrapTenant", tenant.ToString(), "-RepositoryRoot", root.FullName }) start.ArgumentList.Add(argument);
        start.Environment["EXTRACTION_ADMIN_CONNECTION"] = Connection("master");
        using var process = System.Diagnostics.Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync(); await process.WaitForExitAsync();
        if (process.ExitCode != 0) Assert.Fail(await stdout.WaitAsync(TimeSpan.FromSeconds(5)) + await stderr.WaitAsync(TimeSpan.FromSeconds(5)));
        var secretPath = Path.Combine(root.FullName, ".local", prefix + "-extraction-secrets.json");
        using var secrets = JsonDocument.Parse((await File.ReadAllTextAsync(secretPath)).TrimStart('\uFEFF'));
        await using var app = new SqlConnection(secrets.RootElement.GetProperty("CatalogConnection").GetString()); await app.OpenAsync();
        await using (var check = new SqlCommand("SELECT IS_SRVROLEMEMBER('sysadmin'),IS_MEMBER('db_owner')", app))
        { await using var reader = await check.ExecuteReaderAsync(); Assert.True(await reader.ReadAsync()); Assert.Equal(0, reader.GetInt32(0)); Assert.Equal(0, reader.GetInt32(1)); }
        await using var denied = new SqlCommand($"SELECT COUNT(*) FROM [{prefix}_Identity].Saas.AspNetUsers", app);
        await Assert.ThrowsAsync<SqlException>(() => denied.ExecuteScalarAsync());
        await using (var admin = new SqlConnection(Connection(prefix + "_Catalog")))
        {
            await admin.OpenAsync(); await using var seed = new SqlCommand("EXEC sys.sp_set_session_context @key=N'TenantId',@value=@tenant;INSERT Catalog.Ingredients(IngredientId,IngredientCode,IngredientName,UnitOfMeasure) VALUES(1,'FLOUR','Flour','kg')", admin);
            seed.Parameters.AddWithValue("@tenant", tenant); await seed.ExecuteNonQueryAsync();
        }
        var product = JsonSerializer.Serialize(new { ProductCode = "RESTRICTED", ProductName = "Restricted writer", CategoryId = 1, IsKitchenItem = true, IsActive = true, Variants = new[] { new { SkuCode = "RESTRICTED_M", UnitPrice = 99000, IsActive = true, Ingredients = new[] { new { IngredientId = 1, QuantityRequired = 1.25 } } } } });
        await using (var write = new SqlCommand("EXEC sys.sp_set_session_context @key=N'TenantId',@value=@tenant;EXEC Catalog.SaveProduct @Payload=@payload", app))
        { write.Parameters.AddWithValue("@tenant", tenant); write.Parameters.AddWithValue("@payload", product); Assert.True(Convert.ToInt32(await write.ExecuteScalarAsync()) > 0); }
        await using (var direct = new SqlCommand("UPDATE Catalog.Products SET ProductName='unauthorized direct writer'", app)) await Assert.ThrowsAsync<SqlException>(() => direct.ExecuteNonQueryAsync());
        File.Delete(secretPath);
    }
    [FrontendFact]
    public async Task RealOpenidClientAndRedisBffUseIdentityAndCatalogSql()
    {
        using var identityClient = IdentityClient();
        using var catalogClient = catalog.CreateClient(new() { BaseAddress = new Uri("http://domino.localhost"), HandleCookies = false });
        var builder = WebApplication.CreateBuilder(); builder.Configuration["AllowedHosts"] = "*"; builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        await using var bridge = builder.Build();
        bridge.Map("/{**rest}", async context =>
        {
            var isApi = context.Request.Path.StartsWithSegments("/api");
            var downstream = context.Request.Path.StartsWithSegments("/api/catalog") ? catalogClient : identityClient;
            using var message = new HttpRequestMessage(new HttpMethod(context.Request.Method), context.Request.Path + context.Request.QueryString);
            if (HttpMethods.IsPost(context.Request.Method) || HttpMethods.IsPut(context.Request.Method)) { using var buffer = new MemoryStream(); await context.Request.Body.CopyToAsync(buffer); message.Content = new ByteArrayContent(buffer.ToArray()); }
            foreach (var header in context.Request.Headers) if (!message.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray())) message.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            if (!isApi) message.Headers.Host = "identity.localhost";
            using var response = await downstream.SendAsync(message);
            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var name in new[] { "Set-Cookie", "Location", "ETag", "WWW-Authenticate" }) if (response.Headers.TryGetValues(name, out var values)) context.Response.Headers[name] = values.ToArray();
            if (response.Content.Headers.ContentType is { } type) context.Response.ContentType = type.ToString();
            await context.Response.Body.WriteAsync(await response.Content.ReadAsByteArrayAsync());
        });
        await bridge.StartAsync();
        var address = bridge.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var frontend = Environment.GetEnvironmentVariable("PIZZA_FRONTEND_ROOT")!;
        var start = new System.Diagnostics.ProcessStartInfo("node") { WorkingDirectory = frontend, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(frontend, "apps", "web", "tests", "bff-live-smoke.cjs"));
        start.Environment["PIZZA_BFF_TEST_BRIDGE"] = address;
        start.Environment["PIZZA_BFF_TEST_TENANT"] = tenant.ToString();
        start.Environment["PIZZA_BFF_TEST_PASSWORD"] = Password;
        start.Environment["PIZZA_BFF_TEST_CLIENT_SECRET"] = ClientSecret;
        start.Environment["BFF_REDIS_URL"] = Environment.GetEnvironmentVariable("BFF_REDIS_URL") ?? "redis://127.0.0.1:16379";
        using var process = System.Diagnostics.Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(timeout.Token); } catch { process.Kill(entireProcessTree: true); throw; }
        Assert.True(process.ExitCode == 0, await stdout + await stderr);
        await bridge.StopAsync();
    }

    [Fact]
    public async Task IdentityIssuesStoreAudienceAndExtractedDirectoryUsesStoreApi()
    {
        var database = "PizzaERP_StoreExtractionTest_" + suffix;
        await using (var c = new SqlConnection(Connection("master")))
        { await c.OpenAsync(); await using var cmd = new SqlCommand($"CREATE DATABASE [{database}]", c); await cmd.ExecuteNonQueryAsync(); }
        try
        {
            await PizzaERP.Store.Infrastructure.StoreDatabase.InitializeAsync(Connection(database), database);
            using var store = new WebApplicationFactory<StoreService::Program>().WithWebHostBuilder(b => b.UseEnvironment("Development")
                .ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Store"] = Connection(database), ["Authentication:Authority"] = "http://identity.localhost/", ["Authentication:AllowHttpDevelopment"] = "true" }))
                .ConfigureServices(s => s.Configure<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>("Bearer", o => o.BackchannelHttpHandler = identity.Server.CreateHandler())));
            using var client = store.CreateClient(new() { BaseAddress = new Uri("http://domino.localhost") });
            var tokens = await LoginAsync(storeScope: true);
            var bearer = tokens.GetProperty("access_token").GetString();
            client.DefaultRequestHeaders.Authorization = new("Bearer", bearer);
            var created = await client.PostAsJsonAsync("/api/stores", new PizzaERP.Store.Domain.StoreDefinition("OIDC", "OIDC branch", "UTC", [], ["delivery"]));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var body = await created.Content.ReadFromJsonAsync<JsonElement>();
            var id = body.GetProperty("data").GetProperty("storeNumber").GetInt32();
            var http = new DefaultHttpContext(); http.Request.Host = new HostString("domino.localhost"); http.Request.Headers.Authorization = "Bearer " + bearer;
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> { ["Store:DirectoryMode"] = "extracted" }).Build();
            var adapter = new LegacyStoreDirectory(client, new HttpContextAccessor { HttpContext = http }, config);
            Assert.Equal(id, Assert.Single(await adapter.ListAsync(default)).StoreId);
            await adapter.ValidateAsync([id], default);
            var invalid = await Assert.ThrowsAsync<SaasApiException>(() => adapter.ValidateAsync([id + 100], default));
            Assert.Equal(400, invalid.Status);
            var noDualWrite = await Assert.ThrowsAsync<SaasApiException>(() => adapter.CreateAsync(new { }, default));
            Assert.Equal("use_store_api", noDualWrite.Code);
            var oldScope = await LoginAsync();
            client.DefaultRequestHeaders.Authorization = new("Bearer", oldScope.GetProperty("access_token").GetString());
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/stores")).StatusCode);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await using var c = new SqlConnection(Connection("master")); await c.OpenAsync();
            await using var cmd = new SqlCommand($"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]", c);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    public async Task DisposeAsync()
    {
        catalog?.Dispose(); identity?.Dispose();
        SqlConnection.ClearAllPools();
        await using var connection = new SqlConnection(Connection("master")); await connection.OpenAsync();
        foreach (var name in new[] { IdentityDb, CatalogDb }.Concat(extraDatabases))
        {
            if (!name.StartsWith("PizzaERP_ExtractionTest_")) throw new InvalidOperationException();
            await using var command = new SqlCommand($"IF DB_ID(N'{name}') IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END", connection); await command.ExecuteNonQueryAsync();
        }
        foreach (var login in extraLogins) { if (!login.StartsWith("PizzaERP_ExtractionTest_")) throw new InvalidOperationException(); await using var command = new SqlCommand($"IF EXISTS(SELECT 1 FROM sys.server_principals WHERE name=N'{login}') DROP LOGIN [{login}]", connection); await command.ExecuteNonQueryAsync(); }
    }
}

public sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset now = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => now;
    public void Advance(TimeSpan amount) => now += amount;
}

public sealed class FrontendFactAttribute : FactAttribute
{
    public FrontendFactAttribute() { if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PIZZA_FRONTEND_ROOT"))) Skip = "Set PIZZA_FRONTEND_ROOT and start Redis for the cross-repository BFF integration test."; }
}
public sealed class SqlLoginsFactAttribute : FactAttribute
{
    public SqlLoginsFactAttribute() { if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PIZZA_TEST_SQL"))) Skip = "Set PIZZA_TEST_SQL to a disposable mixed-mode SQL instance to test separate service logins."; }
}
