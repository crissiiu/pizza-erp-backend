using System.Data;
using System.Text.Json;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using PizzaERP.Messaging.Kafka;
using Xunit;

public sealed class MessagingTests : IAsyncLifetime
{
    private readonly string database = "PizzaERP_MessagingTest_" + Guid.NewGuid().ToString("N");
    private string Connection(string db)
    {
        var value = Environment.GetEnvironmentVariable("PIZZA_TEST_SQL") ?? "Server=localhost;Integrated Security=true;TrustServerCertificate=true";
        var builder=new SqlConnectionStringBuilder(value) { InitialCatalog=db }; return builder.ConnectionString;
    }
    private MessageStore Store => new(Connection(database));
    private static IntegrationMessage Message() => IntegrationMessage.Create("TestCreated",Guid.NewGuid(),Guid.NewGuid(),1,new { value=1 });
    public async Task InitializeAsync()
    {
        await using var c=new SqlConnection(Connection("master")); await c.OpenAsync();
        await using var command=new SqlCommand($"CREATE DATABASE [{database}]",c); await command.ExecuteNonQueryAsync();
        await Store.InitializeAsync();
        await using var db=await Store.OpenAsync();
        await using var table=new SqlCommand("CREATE TABLE dbo.Effects(Id uniqueidentifier PRIMARY KEY,TenantId uniqueidentifier NOT NULL,Value int NOT NULL)",db); await table.ExecuteNonQueryAsync();
    }
    [Fact]
    public async Task DuplicateDeliveryHasOneEffectAndOneReply()
    {
        var message=Message();
        async Task Effect(SqlConnection c,SqlTransaction tx,IntegrationMessage m,CancellationToken ct)
        {
            await using var cmd=new SqlCommand("INSERT dbo.Effects VALUES(@id,@tenant,1)",c,tx);
            cmd.Parameters.AddWithValue("@id",m.MessageId);cmd.Parameters.AddWithValue("@tenant",m.TenantId);await cmd.ExecuteNonQueryAsync(ct);
            await MessageStore.EnqueueAsync(c,tx,"pizza.test.replies.v1",m,ct);
        }
        Assert.True(await Store.ProcessAsync("test",message,Effect));
        Assert.False(await Store.ProcessAsync("test",message,Effect));
        Assert.Equal(1,await Count("dbo.Effects")); Assert.Equal(1,await Count("Messaging.Outbox"));
    }
    [Fact]
    public async Task FailureRollsBackEffectInboxAndReply()
    {
        var message=Message();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Store.ProcessAsync("test",message,async (c,tx,m,ct) =>
        {
            await using var cmd=new SqlCommand("INSERT dbo.Effects VALUES(@id,@tenant,1)",c,tx);
            cmd.Parameters.AddWithValue("@id",m.MessageId);cmd.Parameters.AddWithValue("@tenant",m.TenantId);await cmd.ExecuteNonQueryAsync(ct);
            await MessageStore.EnqueueAsync(c,tx,"pizza.test.replies.v1",m,ct);
            throw new InvalidOperationException("Simulated crash before commit");
        }));
        Assert.Equal(0,await Count("dbo.Effects")); Assert.Equal(0,await Count("Messaging.Inbox")); Assert.Equal(0,await Count("Messaging.Outbox"));
    }
    [Fact]
    public async Task LeaseBlocksOtherDispatcherAndExpiredLeaseCanBeRecovered()
    {
        var m=Message();await Enqueue("pizza.test.v1",m);
        var first=await Store.ClaimAsync(Guid.NewGuid(),TimeSpan.FromSeconds(60),default);
        Assert.NotNull(first);Assert.Null(await Store.ClaimAsync(Guid.NewGuid(),TimeSpan.FromSeconds(60),default));
        await using var c=await Store.OpenAsync();await using var cmd=new SqlCommand("UPDATE Messaging.Outbox SET LeaseUntil=DATEADD(second,-1,SYSUTCDATETIME())",c);await cmd.ExecuteNonQueryAsync();
        var second=await Store.ClaimAsync(Guid.NewGuid(),TimeSpan.FromSeconds(60),default);
        Assert.Equal(first!.Id,second!.Id);
    }
    [Fact]
    [Trait("Category","Kafka")]
    public async Task RealKafkaOutboxPublishesKeyAndEnvelope()
    {
        var bootstrap=Environment.GetEnvironmentVariable("PIZZA_TEST_KAFKA") ?? "localhost:19092";
        var topic="pizza.test."+Guid.NewGuid().ToString("N");
        using var admin=new AdminClientBuilder(new AdminClientConfig { BootstrapServers=bootstrap }).Build();
        await admin.CreateTopicsAsync([new TopicSpecification { Name=topic,NumPartitions=1,ReplicationFactor=1 }]);
        try
        {
            var m=Message();await Enqueue(topic,m);
            using var producer=new ProducerBuilder<string,string>(new ProducerConfig { BootstrapServers=bootstrap,EnableIdempotence=true,Acks=Acks.All,MessageTimeoutMs=10000 }).Build();
            var dispatcher=new OutboxDispatcher(Store,producer,NullLogger<OutboxDispatcher>.Instance);
            Assert.True(await dispatcher.DispatchOneAsync(default));Assert.False(await dispatcher.DispatchOneAsync(default));
            using var consumer=new ConsumerBuilder<string,string>(new ConsumerConfig { BootstrapServers=bootstrap,GroupId=topic,AutoOffsetReset=AutoOffsetReset.Earliest,EnableAutoCommit=false }).Build();
            consumer.Subscribe(topic);using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var record=consumer.Consume(deadline.Token);Assert.Equal(m.Key,record.Message.Key);
            Assert.Equal(m.MessageId,JsonSerializer.Deserialize<IntegrationMessage>(record.Message.Value,IntegrationMessage.Json)!.MessageId);
            consumer.Close();
        }
        finally { await admin.DeleteTopicsAsync([topic]); }
    }
    [Fact]
    [Trait("Category","Kafka")]
    public async Task ConsumerParksInvalidEnvelopeAndProcessesDuplicateOnlyOnce()
    {
        var bootstrap=Environment.GetEnvironmentVariable("PIZZA_TEST_KAFKA")??"localhost:19092";
        var topic="pizza.consumer.test."+Guid.NewGuid().ToString("N");
        using var admin=new AdminClientBuilder(new AdminClientConfig{BootstrapServers=bootstrap}).Build();
        await admin.CreateTopicsAsync([new TopicSpecification{Name=topic,NumPartitions=1,ReplicationFactor=1}]);
        var duplicate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener=new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished=(instrument,l)=>{if(instrument.Meter.Name=="PizzaERP.Messaging"&&instrument.Name=="pizza.messaging.duplicates")l.EnableMeasurementEvents(instrument);};
        listener.SetMeasurementEventCallback<long>((_,value,_,_)=>{if(value>0)duplicate.TrySetResult();});listener.Start();
        var client=KafkaClients.Consumer(new ConsumerConfig{BootstrapServers=bootstrap,GroupId=topic,AutoOffsetReset=AutoOffsetReset.Earliest});
        using var worker=new DurableConsumer(client,new ConsumerSettings(topic,[topic]),Store,new EffectHandler(),NullLogger<DurableConsumer>.Instance);
        try
        {
            await worker.StartAsync(default);
            using var producer=KafkaClients.Producer(new ProducerConfig{BootstrapServers=bootstrap});
            await producer.ProduceAsync(topic,new(){Key="invalid",Value="not-json"});
            var m=Message();var body=JsonSerializer.Serialize(m,IntegrationMessage.Json);
            await producer.ProduceAsync(topic,new(){Key=m.Key,Value=body});
            await producer.ProduceAsync(topic,new(){Key=m.Key,Value=body});
            await duplicate.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(1,await Count("dbo.Effects"));Assert.Equal(1,await Count("Messaging.Inbox"));Assert.Equal(1,await Count("Messaging.Quarantine"));
        }
        finally
        {
            using var shutdown=new CancellationTokenSource(TimeSpan.FromSeconds(10));await worker.StopAsync(shutdown.Token);
            await admin.DeleteTopicsAsync([topic]);
        }
    }
    [Fact]
    public async Task SameKeyCannotOvertakeAnUnsentLeasedMessage()
    {
        var first = Message(); await Enqueue("pizza.ordering.test", first);
        await Enqueue("pizza.ordering.test", first with { MessageId=Guid.NewGuid(), AggregateVersion=2 });
        var owner = Guid.NewGuid(); var claimed = await Store.ClaimAsync(owner,TimeSpan.FromSeconds(60),default);
        Assert.NotNull(claimed);
        Assert.Null(await Store.ClaimAsync(Guid.NewGuid(),TimeSpan.FromSeconds(60),default));
        await Enqueue("pizza.ordering.test", Message());
        var other = await Store.ClaimAsync(Guid.NewGuid(),TimeSpan.FromSeconds(60),default);
        Assert.NotNull(other); Assert.NotEqual(claimed!.Key,other!.Key);
        await Store.MarkSentAsync(claimed.Id,owner,default);
        var next=await Store.ClaimAsync(Guid.NewGuid(),TimeSpan.FromSeconds(60),default);
        Assert.Equal(2,JsonSerializer.Deserialize<IntegrationMessage>(next!.Envelope,IntegrationMessage.Json)!.AggregateVersion);
    }

    [Fact]
    public async Task ReplayIsAtomicAuditedAndIdempotentAndKeepsMessageIdentity()
    {
        var m=Message(); var body=JsonSerializer.Serialize(m,IntegrationMessage.Json);
        await Store.QuarantineAsync("test","pizza.replay.test",0,42,body,default,m.Key,"retry-exhausted",3);
        var request=new ReplayRequest(Guid.NewGuid(),"test","pizza.replay.test",0,42,"operator","dependency repaired");
        var outbox=await Store.ReplayAsync(request);
        Assert.Equal(outbox,await Store.ReplayAsync(request));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>Store.ReplayAsync(request with { Reason="different request" }));
        Assert.Equal(1,await Count("Messaging.Outbox")); Assert.Equal(1,await Count("Messaging.ReplayAudit"));
        Assert.Equal(1,await Count("Messaging.Quarantine"));
        var delivery=await Store.ClaimAsync(Guid.NewGuid(),TimeSpan.FromSeconds(60),default);
        Assert.Equal(m.MessageId,JsonSerializer.Deserialize<IntegrationMessage>(delivery!.Envelope,IntegrationMessage.Json)!.MessageId);
        await Store.ProcessAsync("test",m,new EffectHandler().HandleAsync);
        Assert.False(await Store.ProcessAsync("test",m,new EffectHandler().HandleAsync));
        Assert.Equal(1,await Count("dbo.Effects"));
    }

    [Fact]
    public async Task ReplayRejectsMalformedOrWrongKeyWithoutAuditOrOutbox()
    {
        await Store.QuarantineAsync("test","pizza.replay.test",0,0,"not-json",default,"bad");
        await Assert.ThrowsAsync<JsonException>(()=>Store.ReplayAsync(new(Guid.NewGuid(),"test","pizza.replay.test",0,0,"operator","repair")));
        var m=Message();
        await Store.QuarantineAsync("test","pizza.replay.test",0,1,JsonSerializer.Serialize(m,IntegrationMessage.Json),default,"bad-key");
        await Assert.ThrowsAsync<InvalidDataException>(()=>Store.ReplayAsync(new(Guid.NewGuid(),"test","pizza.replay.test",0,1,"operator","repair")));
        Assert.Equal(0,await Count("Messaging.Outbox")); Assert.Equal(0,await Count("Messaging.ReplayAudit"));
    }

    [Fact]
    public async Task SchemaUpgradeCanRunTwice()
    {
        await Store.InitializeAsync(); await Store.InitializeAsync();
        await Enqueue("pizza.upgrade.test",Message());
        Assert.NotNull(await Store.ClaimAsync(Guid.NewGuid(),TimeSpan.FromSeconds(60),default));
    }

    [Fact]
    [Trait("Category","Kafka")]
    public async Task PublishBeforeAckCrashRedeliversSameIdentityWithoutDuplicateEffect()
    {
        var bootstrap=Environment.GetEnvironmentVariable("PIZZA_TEST_KAFKA")??"localhost:19092";
        var topic="pizza.crash."+Guid.NewGuid().ToString("N");
        using var admin=new AdminClientBuilder(new AdminClientConfig{BootstrapServers=bootstrap}).Build();
        await admin.CreateTopicsAsync([new TopicSpecification{Name=topic,NumPartitions=1,ReplicationFactor=1}]);
        try
        {
            var m=Message();await Enqueue(topic,m);
            using var producer=KafkaClients.Producer(new ProducerConfig{BootstrapServers=bootstrap});
            var broken=new OutboxDispatcher(Store,producer,NullLogger<OutboxDispatcher>.Instance,new ThrowAfterPublish());
            await Assert.ThrowsAsync<IOException>(()=>broken.DispatchOneAsync(default));
            await using(var c=await Store.OpenAsync())
            {
                await using var cmd=new SqlCommand("UPDATE Messaging.Outbox SET LeaseUntil=DATEADD(second,-1,SYSUTCDATETIME()) WHERE SentAt IS NULL",c);
                Assert.Equal(1,await cmd.ExecuteNonQueryAsync());
            }
            Assert.True(await new OutboxDispatcher(Store,producer,NullLogger<OutboxDispatcher>.Instance).DispatchOneAsync(default));
            using var consumer=KafkaClients.Consumer(new ConsumerConfig{BootstrapServers=bootstrap,GroupId=topic});consumer.Subscribe(topic);
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(25));
            for(var n=0;n<2;n++)
            {
                var record=consumer.Consume(timeout.Token);var message=JsonSerializer.Deserialize<IntegrationMessage>(record.Message.Value,IntegrationMessage.Json)!;
                Assert.Equal(m.MessageId,message.MessageId);await Store.ProcessAsync(topic,message,new EffectHandler().HandleAsync);
            }
            Assert.Equal(1,await Count("dbo.Effects"));consumer.Close();
        }
        finally{await admin.DeleteTopicsAsync([topic]);}
    }
    [Fact]
    [Trait("Category","Kafka")]
    public async Task VersionGateAndExhaustedRetriesParkBeforeOffsetAndAllowNextRecord()
    {
        var bootstrap=Environment.GetEnvironmentVariable("PIZZA_TEST_KAFKA")??"localhost:19092";
        var topic="pizza.retry."+Guid.NewGuid().ToString("N");
        using var admin=new AdminClientBuilder(new AdminClientConfig{BootstrapServers=bootstrap}).Build();
        await admin.CreateTopicsAsync([new TopicSpecification{Name=topic,NumPartitions=1,ReplicationFactor=1}]);
        var handler=new RetryHandler();
        var client=KafkaClients.Consumer(new ConsumerConfig{BootstrapServers=bootstrap,GroupId=topic});
        using var worker=new DurableConsumer(client,new ConsumerSettings(topic,[topic],2,TimeSpan.FromMilliseconds(30),["TestCreated"]),
            Store,handler,NullLogger<DurableConsumer>.Instance);
        try
        {
            await worker.StartAsync(default);
            using var producer=KafkaClients.Producer(new ProducerConfig{BootstrapServers=bootstrap});
            var m=Message();
            foreach(var item in new[]{m with {SchemaVersion=2},m with {MessageId=Guid.NewGuid(),Type="Unknown.v1"},m,m with {MessageId=Guid.NewGuid(),AggregateVersion=2}})
                await producer.ProduceAsync(topic,new(){Key=item.Key,Value=JsonSerializer.Serialize(item,IntegrationMessage.Json)});
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while(await Count("dbo.Effects")!=1)await Task.Delay(50,deadline.Token);
            // Give Commit a chance, then query committed offsets using an independent Kafka client.
            using var observer=KafkaClients.Consumer(new ConsumerConfig{BootstrapServers=bootstrap,GroupId=topic});
            while(observer.Committed([new TopicPartition(topic,0)],TimeSpan.FromSeconds(5))[0].Offset.Value!=4)
                await Task.Delay(50,deadline.Token);
            Assert.Equal(3,await Count("Messaging.Quarantine"));Assert.Equal(1,await Count("Messaging.Inbox"));
            Assert.Equal(2,handler.Attempts);
            await using var c=await Store.OpenAsync();await using var cmd=new SqlCommand("SELECT Attempts FROM Messaging.Quarantine WHERE Reason='retry-exhausted'",c);
            Assert.Equal(2,(int)(await cmd.ExecuteScalarAsync())!);
        }
        finally
        {
            using var shutdown=new CancellationTokenSource(TimeSpan.FromSeconds(10));await worker.StopAsync(shutdown.Token);
            await admin.DeleteTopicsAsync([topic]);
        }
    }
    private sealed class RetryHandler:IMessageHandler
    {
        public int Attempts;
        public async Task HandleAsync(SqlConnection c,SqlTransaction tx,IntegrationMessage m,CancellationToken token)
        {
            if(m.AggregateVersion==1){Interlocked.Increment(ref Attempts);throw new IOException("transient dependency error");}
            await new EffectHandler().HandleAsync(c,tx,m,token);
        }
    }

    private sealed class ThrowAfterPublish:IDeliveryCheckpoint
    {
        public Task AfterPublishAsync(OutboxDelivery delivery,CancellationToken token)=>throw new IOException("crash after Kafka ack before sent");
        public Task AfterDatabaseCommitAsync(IntegrationMessage message,CancellationToken token)=>Task.CompletedTask;
    }

    private sealed class EffectHandler:IMessageHandler
    {
        public async Task HandleAsync(SqlConnection c,SqlTransaction tx,IntegrationMessage m,CancellationToken token)
        {
            await using var context=new SqlCommand("SELECT CONVERT(uniqueidentifier,SESSION_CONTEXT(N'TenantId'))",c,tx);
            Assert.Equal(m.TenantId,(Guid)(await context.ExecuteScalarAsync(token))!);
            await using var cmd=new SqlCommand("INSERT dbo.Effects VALUES(@id,@tenant,1)",c,tx);
            cmd.Parameters.AddWithValue("@id",m.MessageId);cmd.Parameters.AddWithValue("@tenant",m.TenantId);await cmd.ExecuteNonQueryAsync(token);
        }
    }
    private async Task Enqueue(string topic,IntegrationMessage m)
    {
        await using var c=await Store.OpenAsync();await using var tx=(SqlTransaction)await c.BeginTransactionAsync();
        await MessageStore.EnqueueAsync(c,tx,topic,m);await tx.CommitAsync();
    }
    private async Task<int> Count(string table)
    {
        await using var c=await Store.OpenAsync();await using var cmd=new SqlCommand($"SELECT COUNT(*) FROM {table}",c);return (int)(await cmd.ExecuteScalarAsync())!;
    }
    public async Task DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        if(!database.StartsWith("PizzaERP_MessagingTest_",StringComparison.Ordinal))throw new InvalidOperationException("Unsafe database cleanup");
        await using var c=new SqlConnection(Connection("master"));await c.OpenAsync();
        await using var cmd=new SqlCommand($"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]",c);await cmd.ExecuteNonQueryAsync();
    }
}
