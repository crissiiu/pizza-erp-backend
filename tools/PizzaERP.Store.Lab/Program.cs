using System.Data;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Data.SqlClient;
using Microsoft.IdentityModel.Tokens;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Store.Application;
using PizzaERP.Store.Domain;
using PizzaERP.Store.Infrastructure;
using PizzaERP.Ordering.Infrastructure;
using IsolationLevel = System.Data.IsolationLevel;

if (args.Length == 0) throw new ArgumentException("Commands: init, authority, create, status, verify, dispatch, consume, admit, replay, drop. Use --database/--projection with lab database names.");
string Option(string name, string? fallback = null)
{
    var index = Array.IndexOf(args, "--" + name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback ?? throw new ArgumentException("Missing --" + name);
}
string Database(string option, string prefix)
{
    var name = Option(option);
    if (!Regex.IsMatch(name, "^" + prefix + "[A-Za-z0-9_]{1,60}$")) throw new ArgumentException("Refusing non-lab database: " + name);
    return name;
}
string Connection(string name) => new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PIZZA_LAB_SQL")
    ?? "Server=localhost;Integrated Security=true;TrustServerCertificate=true") { InitialCatalog = name }.ConnectionString;
string Source() => Connection(Database("database", "PizzaERP_StoreLab_"));
string Target() => Connection(Database("projection", "PizzaERP_OrderingStoreLab_"));
Guid Tenant() => Guid.Parse(Option("tenant"));
string Topic()
{
    var topic = Option("topic");
    if (!Regex.IsMatch(topic, "^pizza\\.lab\\.store\\.[a-z0-9_-]{1,80}$")) throw new ArgumentException("Only pizza.lab.store.* topics accepted.");
    return topic;
}
void Print(object value) => Console.WriteLine(JsonSerializer.Serialize(value, new JsonSerializerOptions(IntegrationMessage.Json) { WriteIndented = true }));
var bootstrap = Environment.GetEnvironmentVariable("PIZZA_TEST_KAFKA") ?? "localhost:19092";
using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); };
switch (args[0])
{
    case "authority":
    {
        // Loopback-only disposable issuer. Production API authentication is unchanged; never trust this issuer outside the lab.
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = Guid.NewGuid().ToString("N") };
        var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = key.KeyId });
        const string issuer = "http://127.0.0.1:5490";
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
                new("scope", query["scope"].FirstOrDefault() ?? "store"), new("all_stores", query["allStores"].FirstOrDefault() ?? "true") };
            foreach (var permission in (query["permissions"].FirstOrDefault() ?? "store.read,store.write").Split(',')) claims.Add(new("permission", permission));
            foreach (var number in (query["stores"].FirstOrDefault() ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)) claims.Add(new("store", number));
            var token = new JwtSecurityToken(issuer, query["audience"].FirstOrDefault() ?? "pizza-store", claims, DateTime.UtcNow.AddSeconds(-1), DateTime.UtcNow.AddMinutes(5), new(key, SecurityAlgorithms.RsaSha256));
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new { access_token = new JwtSecurityTokenHandler().WriteToken(token), token_type = "Bearer", expires_in = 300 });
        });
        await app.RunAsync(shutdown.Token); break;
    }
    case "init":
    case "drop":
    {
        var source = Database("database", "PizzaERP_StoreLab_"); var target = Database("projection", "PizzaERP_OrderingStoreLab_");
        await using var c = new SqlConnection(Connection("master")); await c.OpenAsync();
        foreach (var database in new[] { source, target })
        {
            await using var cmd = new SqlCommand(args[0] == "init" ? $"CREATE DATABASE [{database}]" : $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]", c);
            await cmd.ExecuteNonQueryAsync();
        }
        if (args[0] == "init") { await StoreDatabase.InitializeAsync(Source(), source); await StoreProjection.InitializeAsync(Target(), target); }
        Print(new { command = args[0], source, target }); break;
    }
    case "create":
    {
        var definition = new StoreDefinition(Option("code", "LAB"), "Manual lab branch", Option("timezone", "UTC"),
            Enum.GetValues<DayOfWeek>().Select(d => new OpeningHours(d, new(0, 0), new(23, 59))).ToArray(), ["delivery"]);
        Print(await new StoreRepository(Source(), TimeProvider.System).CreateAsync(new(Tenant(), true, []), definition, default)); break;
    }
    case "drop-topic":
    {
        var topic = Topic(); var group = "pizza.lab.ordering." + Database("projection", "PizzaERP_OrderingStoreLab_").ToLowerInvariant();
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build();
        try { await admin.DeleteTopicsAsync([topic]); }
        catch (DeleteTopicsException e) when (e.Results.All(r => r.Error.Code == ErrorCode.UnknownTopicOrPart)) { }
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (true)
        {
            try { await admin.DeleteGroupsAsync([group]); break; }
            catch (DeleteGroupsException e) when (e.Results.All(r => r.Error.Code == ErrorCode.GroupIdNotFound)) { break; }
            catch (DeleteGroupsException e) when (e.Results.All(r => r.Error.Code == ErrorCode.NonEmptyGroup) && DateTimeOffset.UtcNow < deadline)
            { await Task.Delay(1000, shutdown.Token); }
        }
        Print(new { deletedTopic = topic, group }); break;
    }
    case "status":
        Print(await new StoreRepository(Source(), TimeProvider.System).ChangeAsync(new(Tenant(), true, []), Guid.Parse(Option("store")), long.Parse(Option("version")), null, bool.Parse(Option("open")), default)); break;
    case "verify":
        Print(new { verified = await new StoreRepository(Source(), TimeProvider.System).VerifyDueAsync(default) }); break;
    case "dispatch":
    {
        var topic = Topic();
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build();
        try { await admin.CreateTopicsAsync([new TopicSpecification { Name = topic, NumPartitions = 1, ReplicationFactor = 1 }]); }
        catch (CreateTopicsException e) when (e.Results.All(r => r.Error.Code == ErrorCode.TopicAlreadyExists)) { }
        await using var c = new SqlConnection(Source()); await c.OpenAsync();
        await using var cmd = new SqlCommand("UPDATE Messaging.Outbox SET Topic=@topic WHERE SentAt IS NULL", c); cmd.Parameters.AddWithValue("@topic", topic); await cmd.ExecuteNonQueryAsync();
        using var producer = KafkaClients.Producer(new() { BootstrapServers = bootstrap });
        using var logs = LoggerFactory.Create(b => b.AddSimpleConsole());
        using var dispatcher = new OutboxDispatcher(new MessageStore(Source()), producer, logs.CreateLogger<OutboxDispatcher>());
        var count = 0; while (await dispatcher.DispatchOneAsync(shutdown.Token)) count++;
        Print(new { sent = count, topic }); break;
    }
    case "consume":
    {
        var topic = Topic(); var group = "pizza.lab.ordering." + Database("projection", "PizzaERP_OrderingStoreLab_").ToLowerInvariant();
        using var logs = LoggerFactory.Create(b => b.AddSimpleConsole());
        var consumer = KafkaClients.Consumer(new() { BootstrapServers = bootstrap, GroupId = group, SessionTimeoutMs = 6000, HeartbeatIntervalMs = 1000 });
        using var worker = new DurableConsumer(consumer, new(group, [topic], SupportedTypes: StoreProjection.Types), new MessageStore(Target()), new StoreProjection(TimeProvider.System), logs.CreateLogger<DurableConsumer>());
        await worker.StartAsync(shutdown.Token);
        try { await Task.Delay(Timeout.Infinite, shutdown.Token); } catch (OperationCanceledException) { }
        await worker.StopAsync(default); break;
    }
    case "admit":
    {
        await using var c = new SqlConnection(Target()); await c.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable);
        Print(await StoreProjection.CheckAdmissionAsync(c, tx, Tenant(), Guid.Parse(Option("store")), DateTimeOffset.UtcNow,
            TimeSpan.FromSeconds(int.Parse(Option("max-age", "60"))), Option("capability", "delivery")));
        var hold = int.Parse(Option("hold-seconds", "0"));
        if (hold < 0 || hold > 30) throw new ArgumentException("Hold 0-30 seconds only.");
        if (hold > 0) { Console.WriteLine("Holding admission transaction; local close must wait."); await Task.Delay(TimeSpan.FromSeconds(hold), shutdown.Token); }
        await tx.CommitAsync(); break;
    }
    case "replay":
    {
        await using var c = new SqlConnection(Source()); await c.OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        await using var cmd = new SqlCommand("SELECT Envelope FROM Messaging.Outbox WHERE DeliverySequence=@sequence", c, tx); cmd.Parameters.AddWithValue("@sequence", long.Parse(Option("sequence")));
        var message = JsonSerializer.Deserialize<IntegrationMessage>((string)(await cmd.ExecuteScalarAsync() ?? throw new ArgumentException("Sequence not found")), IntegrationMessage.Json)!;
        if (args.Contains("--new-id")) message = message with { MessageId = Guid.NewGuid() };
        await MessageStore.EnqueueAsync(c, tx, Topic(), message); await tx.CommitAsync(); Print(new { message.MessageId, message.AggregateVersion }); break;
    }
    default: throw new ArgumentException("Unknown lab command.");
}
