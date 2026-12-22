using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PizzaERP.Modules.Identity.Infrastructure.Saas;
using RabbitMQ.Client;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddDbContext<SaasDbContext>(o => o.UseSqlServer(builder.Configuration.GetConnectionString("SaasControl") ?? throw new InvalidOperationException("Set ConnectionStrings__SaasControl.")));
builder.Services.AddHostedService<SampleWorker>();
await builder.Build().RunAsync();

public sealed class SampleWorker(IServiceScopeFactory scopes, IConfiguration config, ILogger<SampleWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var role = config["Service:Role"] ?? "worker";
        if (role is not ("worker" or "dispatcher" or "result")) throw new InvalidOperationException("Service:Role must be dispatcher, worker or result.");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var factory = new ConnectionFactory { Uri = new Uri(config["RabbitMQ:Uri"] ?? throw new InvalidOperationException("Set RabbitMQ__Uri using a per-service credential.")), AutomaticRecoveryEnabled = false };
                await using var connection = await factory.CreateConnectionAsync(stoppingToken);
                await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), stoppingToken);
                // Topology is provisioned separately; credentials are restricted to this role.
                while (!stoppingToken.IsCancellationRequested)
                {
                    if (role == "dispatcher") await DispatchAsync(channel, stoppingToken);
                    else await ConsumeAsync(channel, role == "worker" ? "sample.requested" : "sample.completed", stoppingToken);
                    await Task.Delay(250, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { log.LogError(error, "Sample service {Role} disconnected; retrying", role); await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
        }
    }
    private async Task DispatchAsync(IChannel channel, CancellationToken token)
    {
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<SaasDbContext>();
        var now = DateTimeOffset.UtcNow;
        var message = await db.Outbox.AsNoTracking().Where(x => x.SentAt == null && (x.LeaseUntil == null || x.LeaseUntil < now)).OrderBy(x => x.CreatedAt).FirstOrDefaultAsync(token);
        if (message is null) return;
        var claimed = await db.Outbox.Where(x => x.Id == message.Id && x.SentAt == null && (x.LeaseUntil == null || x.LeaseUntil < now))
            .ExecuteUpdateAsync(x => x.SetProperty(m => m.LeaseUntil, now.AddMinutes(1)).SetProperty(m => m.Attempts, m => m.Attempts + 1), token);
        if (claimed == 0) return;
        var props = new BasicProperties { Persistent = true, MessageId = message.Id.ToString(), ContentType = "application/json", Type = message.Type };
        var key = message.Type == "SampleJobRequested.v1" ? "requested" : message.Type == "SampleJobCompleted.v1" ? "completed" : throw new InvalidOperationException("Unknown outbox type.");
        await channel.BasicPublishAsync("sample.events", key, true, props, Encoding.UTF8.GetBytes(message.Payload), token);
        await db.Outbox.Where(x => x.Id == message.Id).ExecuteUpdateAsync(x => x.SetProperty(m => m.SentAt, DateTimeOffset.UtcNow), token);
    }
    private async Task ConsumeAsync(IChannel channel, string queue, CancellationToken token)
    {
        var delivery = await channel.BasicGetAsync(queue, false, token);
        if (delivery is null) return;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (delivery.Body.Length > 10000) throw new InvalidDataException("Oversized message.");
                var message = JsonSerializer.Deserialize<SampleEnvelope>(delivery.Body.Span) ?? throw new InvalidDataException("Invalid envelope.");
                if (message.SchemaVersion != 1 || message.TenantId == Guid.Empty || message.MessageId == Guid.Empty || message.JobId == Guid.Empty || message.Value is not { Length: <= 500 } || delivery.BasicProperties.MessageId != message.MessageId.ToString()) throw new InvalidDataException("Invalid envelope.");
                using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<SaasDbContext>();
                await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
                if (!await db.Inbox.AnyAsync(x => x.TenantId == message.TenantId && x.MessageId == message.MessageId, token))
                {
                    var tenant = await db.Tenants.SingleOrDefaultAsync(x => x.Id == message.TenantId && x.IsActive, token);
                    if (tenant is null || !SaasPermissions.Features(tenant).Contains("sample")) throw new InvalidDataException("Tenant inactive or not entitled.");
                    if (queue == "sample.requested")
                    {
                        if (message.Deadline < DateTimeOffset.UtcNow) throw new InvalidDataException("Expired sample job.");
                        var value = message.Uppercase ? message.Value.ToUpperInvariant() : message.Value;
                        if (!await db.Executions.AnyAsync(x => x.TenantId == message.TenantId && x.JobId == message.JobId, token))
                        {
                            db.Executions.Add(new SampleExecution { TenantId = message.TenantId, JobId = message.JobId, Result = value });
                            var result = message with { MessageId = Guid.NewGuid(), Value = value };
                            db.Outbox.Add(new OutboxMessage { Id = result.MessageId, TenantId = message.TenantId, Type = "SampleJobCompleted.v1", Payload = JsonSerializer.Serialize(result) });
                        }
                    }
                    else
                    {
                        var job = await db.SampleJobs.SingleAsync(x => x.Id == message.JobId && x.TenantId == message.TenantId, token);
                        job.State = "Completed"; job.CompletedAt = DateTimeOffset.UtcNow; job.Result = message.Value;
                    }
                    db.Inbox.Add(new InboxMessage { TenantId = message.TenantId, MessageId = message.MessageId });
                    await db.SaveChangesAsync(token);
                }
                await tx.CommitAsync(token); await channel.BasicAckAsync(delivery.DeliveryTag, false, token); return;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                log.LogWarning(error, "Sample message failed on attempt {Attempt}", attempt + 1);
                if (error is InvalidDataException || attempt == 2) { await channel.BasicNackAsync(delivery.DeliveryTag, false, false, token); return; }
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)) + TimeSpan.FromMilliseconds(Random.Shared.Next(100, 500)), token);
            }
        }
    }
}
