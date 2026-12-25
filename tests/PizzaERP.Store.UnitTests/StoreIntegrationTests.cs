extern alias StoreApi;
using System.Data;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Store.Application;
using PizzaERP.Store.Domain;
using PizzaERP.Store.Infrastructure;
using PizzaERP.Ordering.Domain;
using PizzaERP.Ordering.Infrastructure;
using Xunit;
using IsolationLevel = System.Data.IsolationLevel;

public sealed class StoreIntegrationTests : IAsyncLifetime
{
    private readonly string suffix = Guid.NewGuid().ToString("N");
    private readonly Guid tenant = Guid.NewGuid();
    private readonly TestClock clock = new();
    private readonly SymmetricSecurityKey key = new(Encoding.UTF8.GetBytes("store-tests-only-signing-key-12345678901234567890"));
    private WebApplicationFactory<StoreApi::Program> api = null!;
    private string SourceDb => "PizzaERP_StoreTest_" + suffix;
    private string TargetDb => "PizzaERP_OrderingStoreTest_" + suffix;
    private string Connection(string database) => new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PIZZA_TEST_SQL") ?? "Server=localhost;Integrated Security=true;TrustServerCertificate=true") { InitialCatalog = database }.ConnectionString;
    private StoreRepository Repository => new(Connection(SourceDb), clock);
    private StoreActor Owner => new(tenant, true, []);
    private MessageStore ProjectionStore => new(Connection(TargetDb));
    private StoreProjection Handler => new(clock);
    private static StoreDefinition Definition => new("A", "Branch A", "UTC", Enum.GetValues<DayOfWeek>().Select(d => new OpeningHours(d, new(0, 0), new(23, 59))).ToArray(), ["delivery"]);

    public async Task InitializeAsync()
    {
        await using var c = new SqlConnection(Connection("master")); await c.OpenAsync();
        foreach (var name in new[] { SourceDb, TargetDb })
        { await using var cmd = new SqlCommand($"CREATE DATABASE [{name}]", c); await cmd.ExecuteNonQueryAsync(); }
        await StoreDatabase.InitializeAsync(Connection(SourceDb), SourceDb);
        await StoreProjection.InitializeAsync(Connection(TargetDb), TargetDb);
        api = new WebApplicationFactory<StoreApi::Program>().WithWebHostBuilder(b => b.UseEnvironment("Development")
            .ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Store"] = Connection(SourceDb), ["Authentication:Authority"] = "http://issuer.localhost", ["Authentication:AllowHttpDevelopment"] = "true" }))
            .ConfigureServices(s =>
            {
                s.AddSingleton<TimeProvider>(clock);
                s.Configure<JwtBearerOptions>("Bearer", o =>
                {
                    o.Configuration = new OpenIdConnectConfiguration { Issuer = "http://issuer.localhost" };
                    o.Configuration.SigningKeys.Add(key);
                    o.TokenValidationParameters.ValidIssuer = "http://issuer.localhost";
                    o.TokenValidationParameters.IssuerSigningKey = key;
                });
            }));
    }

    private HttpClient Client(Guid? tid = null, string permission = "store.write", bool allStores = true, int[]? stores = null,
        string audience = "pizza-store", string scope = "store", string host = "domino.localhost", bool expired = false, bool wrongKey = false)
    {
        var client = api.CreateClient(new() { BaseAddress = new Uri("http://" + host), AllowAutoRedirect = false });
        var claims = new List<Claim> { new("sub", Guid.NewGuid().ToString()), new("tenant", (tid ?? tenant).ToString()), new("tenant_host", "domino.localhost"),
            new("permission", permission), new("scope", scope), new("all_stores", allStores ? "true" : "false") };
        if (permission == "store.write") claims.Add(new("permission", "store.read"));
        claims.AddRange((stores ?? []).Select(n => new Claim("store", n.ToString())));
        var signingKey = wrongKey ? new SymmetricSecurityKey(Encoding.UTF8.GetBytes("wrong-test-only-signing-key-12345678901234567890")) : key;
        var jwt = new JwtSecurityToken("http://issuer.localhost", audience, claims, notBefore: DateTime.UtcNow.AddHours(-1),
            expires: expired ? DateTime.UtcNow.AddMinutes(-5) : DateTime.UtcNow.AddMinutes(5), signingCredentials: new(signingKey, SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt));
        return client;
    }

    private static async Task<StoreSnapshot> Snapshot(HttpResponseMessage response)
    {
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return json.GetProperty("data").Deserialize<StoreSnapshot>(IntegrationMessage.Json)!;
    }
    private async Task<IntegrationMessage[]> Events()
    {
        await using var c = new SqlConnection(Connection(SourceDb)); await c.OpenAsync();
        await using var cmd = new SqlCommand("SELECT Envelope FROM Messaging.Outbox ORDER BY DeliverySequence", c);
        await using var reader = await cmd.ExecuteReaderAsync(); var messages = new List<IntegrationMessage>();
        while (await reader.ReadAsync()) messages.Add(JsonSerializer.Deserialize<IntegrationMessage>(reader.GetString(0), IntegrationMessage.Json)!);
        return messages.ToArray();
    }
    private Task<bool> Apply(IntegrationMessage message) => ProjectionStore.ProcessAsync("store-tests", message, Handler.HandleAsync);
    private async Task<StoreAdmission> Admission(Guid id)
    {
        await using var c = new SqlConnection(Connection(TargetDb)); await c.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable);
        var result = await StoreProjection.CheckAdmissionAsync(c, tx, tenant, id, clock.GetUtcNow(), TimeSpan.FromSeconds(60), "delivery");
        await tx.CommitAsync(); return result;
    }

    [Fact]
    public async Task ApiPersistsAndProtectsTenantStoreVersionAndAuthentication()
    {
        using var owner = Client();
        var created = await owner.PostAsJsonAsync("/api/stores", Definition);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var store = await Snapshot(created); Assert.Equal("\"1\"", created.Headers.ETag!.Tag);
        Assert.Equal(store, (await Repository.GetAsync(Owner, store.Id, default)) with { Definition = store.Definition });
        Assert.Single(await Events());
        using var otherTenant = Client(tid: Guid.NewGuid());
        Assert.Equal(HttpStatusCode.NotFound, (await otherTenant.GetAsync($"/api/stores/{store.Id}")).StatusCode);
        using var otherStore = Client(allStores: false, stores: [store.StoreNumber + 1]);
        Assert.Equal(HttpStatusCode.NotFound, (await otherStore.GetAsync($"/api/stores/{store.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await otherStore.PostAsJsonAsync("/api/stores", Definition with { Code = "B" })).StatusCode);
        using var assigned = Client(permission: "store.read", allStores: false, stores: [store.StoreNumber]);
        Assert.Equal(HttpStatusCode.OK, (await assigned.GetAsync($"/api/stores/{store.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await assigned.PutAsJsonAsync($"/api/stores/{store.Id}/status", new { isOpen = true })).StatusCode);
        Assert.Equal((HttpStatusCode)428, (await owner.PutAsJsonAsync($"/api/stores/{store.Id}/status", new { isOpen = true })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync($"/api/stores/{store.Id}/status", new { })).StatusCode);
        foreach (var client in new[] { Client(audience: "pizza-catalog"), Client(expired: true), Client(wrongKey: true), Client(host: "evil.localhost") })
        { using (client) Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"/api/stores/{store.Id}")).StatusCode); }
        using var noScope = Client(scope: "catalog");
        Assert.Equal(HttpStatusCode.Forbidden, (await noScope.GetAsync($"/api/stores/{store.Id}")).StatusCode);
        using var anonymous = api.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"/api/stores/{store.Id}")).StatusCode);
        async Task<HttpResponseMessage> Change(bool open)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/stores/{store.Id}/status") { Content = JsonContent.Create(new { isOpen = open }) };
            request.Headers.TryAddWithoutValidation("If-Match", "\"1\""); return await owner.SendAsync(request);
        }
        var responses = await Task.WhenAll(Change(true), Change(true));
        Assert.Single(responses.Where(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Single(responses.Where(r => r.StatusCode == HttpStatusCode.PreconditionFailed));
        Assert.Equal(2, (await Events()).Length);
        Assert.True((await new StoreRepository(Connection(SourceDb), clock).GetAsync(Owner, store.Id, default)).IsOpen);
    }

    [Fact]
    public async Task OptInGatewayPreservesHostEtagAndDownstreamAuthorization()
    {
        var store = await Repository.CreateAsync(Owner, Definition, default);
        using var downstream = api.CreateClient(new() { BaseAddress = new Uri("http://domino.localhost") });
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        await using var bridge = builder.Build();
        bridge.Map("/api/{**rest}", async http =>
        {
            using var message = new HttpRequestMessage(new HttpMethod(http.Request.Method), http.Request.Path + http.Request.QueryString);
            foreach (var header in http.Request.Headers) message.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            using var response = await downstream.SendAsync(message);
            http.Response.StatusCode = (int)response.StatusCode;
            if (response.Headers.ETag is not null) http.Response.Headers.ETag = response.Headers.ETag.ToString();
            await http.Response.WriteAsync(await response.Content.ReadAsStringAsync());
        });
        await bridge.StartAsync();
        try
        {
            var address = bridge.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var gateway = new WebApplicationFactory<PizzaERP.ApiGateway.Program>().WithWebHostBuilder(b => b.UseEnvironment("Development")
                .ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
                { ["Gateway:StoreExtracted"] = "true", ["Gateway:StoreAddress"] = address, ["Gateway:IdentityAddress"] = address,
                  ["Authentication:Authority"] = "http://issuer.localhost", ["Authentication:AllowHttpDevelopment"] = "true" }))
                .ConfigureServices(s => s.Configure<JwtBearerOptions>("Bearer", o =>
                {
                    o.Configuration = new OpenIdConnectConfiguration { Issuer = "http://issuer.localhost" };
                    o.Configuration.SigningKeys.Add(key); o.TokenValidationParameters.ValidIssuer = "http://issuer.localhost";
                    o.TokenValidationParameters.IssuerSigningKey = key;
                })));
            using var client = gateway.CreateClient(new() { BaseAddress = new Uri("http://domino.localhost") });
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"/api/stores/{store.Id}")).StatusCode);
            using var owner = Client(); client.DefaultRequestHeaders.Authorization = owner.DefaultRequestHeaders.Authorization;
            var result = await client.GetAsync($"/api/stores/{store.Id}");
            Assert.Equal(HttpStatusCode.OK, result.StatusCode); Assert.Equal("\"1\"", result.Headers.ETag!.Tag);
            using var other = Client(tid: Guid.NewGuid()); client.DefaultRequestHeaders.Authorization = other.DefaultRequestHeaders.Authorization;
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/stores/{store.Id}")).StatusCode);
            using var noScope = Client(scope: "catalog"); client.DefaultRequestHeaders.Authorization = noScope.DefaultRequestHeaders.Authorization;
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/stores/{store.Id}")).StatusCode);
        }
        finally { await bridge.StopAsync(); }
    }

    [Fact]
    public async Task InvalidDefinitionAndDuplicateCodeDoNotLeavePartialOutbox()
    {
        using var client = Client();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/stores", Definition with { TimeZoneId = "bad/zone" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/stores", new
        { code = "MISSING-DAY", name = "Invalid hours", timeZoneId = "UTC", hours = new[] { new { opens = "09:00:00", closes = "18:00:00" } }, capabilities = new[] { "delivery" } })).StatusCode);
        Assert.Empty(await Events());
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/stores", Definition)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/stores", Definition)).StatusCode);
        Assert.Single(await Events());
        await using var c = new SqlConnection(Connection(SourceDb)); await c.OpenAsync();
        await using var drop = new SqlCommand("DROP TABLE Messaging.Outbox", c); await drop.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<SqlException>(() => Repository.CreateAsync(Owner, Definition with { Code = "B" }, default));
        Assert.Single(await Repository.ListAsync(Owner, default));
    }

    [Fact]
    public async Task ProjectionIgnoresDuplicatesOldVersionsAndOldConfirmationsThenExpires()
    {
        var store = await Repository.CreateAsync(Owner, Definition, default);
        await Repository.ChangeAsync(Owner, store.Id, 1, null, true, default);
        var events = await Events();
        Assert.True(await Apply(events[1])); Assert.False(await Apply(events[1]));
        Assert.True((await Admission(store.Id)).Allowed);
        Assert.True(await Apply(events[0])); Assert.True((await Admission(store.Id)).Allowed);
        clock.Advance(21); Assert.Equal(1, await Repository.VerifyDueAsync(default));
        var heartbeat = (await Events())[^1]; Assert.Equal(2, heartbeat.AggregateVersion);
        Assert.True(await Apply(heartbeat));
        clock.Advance(40); Assert.True((await Admission(store.Id)).Allowed);
        await Apply(events[1] with { MessageId = Guid.NewGuid() });
        clock.Advance(20); Assert.Equal("store_projection_stale", (await Admission(store.Id)).Reason);
        // Closed at v3 always wins, including replay of an open v2 event with a new message id.
        await Repository.ChangeAsync(Owner, store.Id, 2, null, false, default);
        await Apply((await Events())[^1]); await Apply(heartbeat with { MessageId = Guid.NewGuid() });
        Assert.Equal("store_closed", (await Admission(store.Id)).Reason);
    }

    [Fact]
    public async Task MalformedAndConflictingSnapshotsRollbackInboxAndEffect()
    {
        var store = await Repository.CreateAsync(Owner, Definition, default); var message = (await Events())[0];
        await Apply(message);
        var bad = message with { MessageId = Guid.NewGuid(), Payload = JsonSerializer.SerializeToElement(new { store = store with { IsOpen = true }, verifiedAt = message.OccurredAtUtc }, IntegrationMessage.Json) };
        await Assert.ThrowsAsync<InvalidDataException>(() => Apply(bad));
        await Assert.ThrowsAsync<InvalidDataException>(() => Apply(message with { MessageId = Guid.NewGuid(), TenantId = Guid.NewGuid() }));
        await Assert.ThrowsAsync<InvalidDataException>(() => Apply(message with { MessageId = Guid.NewGuid(), Payload = JsonSerializer.SerializeToElement(new { }) }));
        Assert.Equal("store_closed", (await Admission(store.Id)).Reason);
        await using var c = new SqlConnection(Connection(TargetDb)); await c.OpenAsync();
        await using var cmd = new SqlCommand("SELECT COUNT(*) FROM Messaging.Inbox", c); Assert.Equal(1, Convert.ToInt32(await cmd.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task CloseAndAdmissionSerializeOnTheLocalProjection()
    {
        var store = await Repository.CreateAsync(Owner, Definition, default);
        await Repository.ChangeAsync(Owner, store.Id, 1, null, true, default); await Apply((await Events())[^1]);
        await Repository.ChangeAsync(Owner, store.Id, 2, null, false, default); var close = (await Events())[^1];
        await using var c = new SqlConnection(Connection(TargetDb)); await c.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable);
        Assert.True((await StoreProjection.CheckAdmissionAsync(c, tx, tenant, store.Id, clock.GetUtcNow(), TimeSpan.FromSeconds(60), "delivery")).Allowed);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = ProjectionStore.ProcessAsync("close-race", close, async (connection, transaction, message, token) =>
        { entered.SetResult(); await Handler.HandleAsync(connection, transaction, message, token); });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(closing.IsCompleted); // Admission still holds the row lock, including through order persistence.
        await tx.CommitAsync(); await closing.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("store_closed", (await Admission(store.Id)).Reason);
        Assert.Equal(3, (await Admission(store.Id)).StoreVersion);
    }

    [Fact]
    public async Task OfflineImportPreservesLegacyNumbersAndRollsBackTheEntireBatch()
    {
        var importedDefinition = Definition with { Address = "Legacy address 17", Phone = "0900000017" };
        var first = new StoreSnapshot(Guid.NewGuid(), tenant, 17, 1, false, importedDefinition);
        var second = new StoreSnapshot(Guid.NewGuid(), tenant, 32, 1, false, Definition);
        await Assert.ThrowsAsync<SqlException>(() => Repository.ImportAsync(Owner, [first, second]));
        Assert.Empty(await Repository.ListAsync(Owner, default)); Assert.Empty(await Events());
        await Repository.ImportAsync(Owner, [first, second with { Definition = Definition with { Code = "B" } }]);
        using var assigned = Client(permission: "store.read", allStores: false, stores: [17]);
        Assert.Equal(HttpStatusCode.OK, (await assigned.GetAsync($"/api/stores/{first.Id}")).StatusCode);
        Assert.Equal("Legacy address 17", (await Repository.GetAsync(Owner, first.Id, default)).Definition.Address);
        Assert.Equal("0900000017", (await Repository.GetAsync(Owner, first.Id, default)).Definition.Phone);
        Assert.Equal(HttpStatusCode.NotFound, (await assigned.GetAsync($"/api/stores/{second.Id}")).StatusCode);
        Assert.True((await Repository.CreateAsync(Owner, Definition with { Code = "C" }, default)).StoreNumber > 32);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Repository.ImportAsync(Owner, [first]));
    }

    [Fact]
    public async Task RealKafkaDispatchAndDurableConsumerPersistProjection()
    {
        var topic = "pizza.lab.store." + suffix; var bootstrap = Environment.GetEnvironmentVariable("PIZZA_TEST_KAFKA") ?? "localhost:19092";
        var group = "pizza.lab.store." + suffix;
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build();
        await admin.CreateTopicsAsync([new TopicSpecification { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }]);
        try
        {
            var store = await Repository.CreateAsync(Owner, Definition, default);
            await Repository.ChangeAsync(Owner, store.Id, 1, null, true, default);
            await using (var c = new SqlConnection(Connection(SourceDb)))
            { await c.OpenAsync(); await using var cmd = new SqlCommand("UPDATE Messaging.Outbox SET Topic=@topic", c); cmd.Parameters.AddWithValue("@topic", topic); await cmd.ExecuteNonQueryAsync(); }
            using var producer = KafkaClients.Producer(new() { BootstrapServers = bootstrap });
            var dispatcher = new OutboxDispatcher(new MessageStore(Connection(SourceDb)), producer, NullLogger<OutboxDispatcher>.Instance);
            Assert.True(await dispatcher.DispatchOneAsync(default)); Assert.True(await dispatcher.DispatchOneAsync(default)); Assert.False(await dispatcher.DispatchOneAsync(default));
            var malformed = IntegrationMessage.Create("StoreUpdated.v1", tenant, store.Id, 3, new { store = new { isOpen = true } });
            await producer.ProduceAsync(topic, new() { Key = malformed.Key, Value = JsonSerializer.Serialize(malformed, IntegrationMessage.Json) });
            var consumer = KafkaClients.Consumer(new() { BootstrapServers = bootstrap, GroupId = group, AutoOffsetReset = AutoOffsetReset.Earliest });
            using var worker = new DurableConsumer(consumer, new(group, [topic], SupportedTypes: StoreProjection.Types), ProjectionStore, Handler, NullLogger<DurableConsumer>.Instance);
            await worker.StartAsync(default);
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                while (!(await Admission(store.Id)).Allowed) await Task.Delay(100, deadline.Token);
                Assert.Equal(2, (await Admission(store.Id)).StoreVersion);
                while (true)
                {
                    await using var c = new SqlConnection(Connection(TargetDb)); await c.OpenAsync();
                    await using var cmd = new SqlCommand("SELECT COUNT(*) FROM Messaging.Quarantine WHERE Reason='permanent-handler-error'", c);
                    if (Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 1) break;
                    await Task.Delay(100, deadline.Token);
                }
            }
            finally { await worker.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token); }
        }
        finally
        {
            await admin.DeleteTopicsAsync([topic]);
            try { await admin.DeleteGroupsAsync([group]); }
            catch (DeleteGroupsException e) when (e.Results.All(r => r.Error.Code == ErrorCode.GroupIdNotFound)) { }
        }
    }

    public async Task DisposeAsync()
    {
        if (api is not null) await api.DisposeAsync();
        SqlConnection.ClearAllPools();
        await using var c = new SqlConnection(Connection("master")); await c.OpenAsync();
        foreach (var name in new[] { SourceDb, TargetDb })
        { await using var cmd = new SqlCommand($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]", c); await cmd.ExecuteNonQueryAsync(); }
    }
    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.Parse("2026-12-28T12:00:00Z");
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(int seconds) => now = now.AddSeconds(seconds);
    }
}
