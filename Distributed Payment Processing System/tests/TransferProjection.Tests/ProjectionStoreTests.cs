using System.Text.Json;
using Confluent.Kafka;
using Npgsql;
using TransferProjection.Worker;

namespace TransferProjection.Tests;

public sealed class ProjectionStoreTests : IAsyncLifetime
{
    private readonly string _schema = $"projection_tests_{Guid.NewGuid():N}";
    private NpgsqlDataSource _dataSource = null!;
    private ProjectionStore _store = null!;

    public async Task InitializeAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__ProjectionTestDatabase")
            ?? throw new InvalidOperationException("Set ConnectionStrings__ProjectionTestDatabase.");
        _dataSource = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(connectionString)
        {
            SearchPath = _schema, Pooling = false
        }.ConnectionString);
        await ExecuteAsync($"CREATE SCHEMA {_schema}");
        _store = new ProjectionStore(_dataSource);
        await _store.InitializeAsync(default);
    }

    public async Task DisposeAsync()
    {
        await ExecuteAsync($"DROP SCHEMA IF EXISTS {_schema} CASCADE");
        await _dataSource.DisposeAsync();
    }

    [Fact]
    public async Task ReplayAndLateEventAfterRestartDoNotRegressProjection()
    {
        var id = Guid.NewGuid();
        var last = TransferEventTests.Event(id, 4, "Succeeded");
        Assert.True(await _store.ApplyAsync(last, default));
        var restarted = new ProjectionStore(_dataSource);
        await restarted.InitializeAsync(default);
        Assert.False(await restarted.ApplyAsync(last, default));
        Assert.True(await restarted.ApplyAsync(TransferEventTests.Event(id, 1, "Processing"), default));
        Assert.Equal((4L, "Succeeded", 2L), await ReadAsync(id));
    }

    [Fact]
    public async Task ProjectionFailureRollsBackInbox()
    {
        var id = Guid.NewGuid();
        var message = TransferEventTests.Event(id, 4, "Succeeded");
        await ExecuteAsync("ALTER TABLE transfer_status_projection ADD CONSTRAINT reject_test CHECK (status <> 'Succeeded')");
        await Assert.ThrowsAsync<PostgresException>(() => _store.ApplyAsync(message, default));
        Assert.Equal(0L, await InboxCountAsync());
        await ExecuteAsync("ALTER TABLE transfer_status_projection DROP CONSTRAINT reject_test");
        Assert.True(await _store.ApplyAsync(message, default));
        Assert.Equal((4L, "Succeeded", 1L), await ReadAsync(id));
    }

    [Fact]
    public async Task ConcurrentDuplicateAndOlderEventHaveSingleEffect()
    {
        var id = Guid.NewGuid();
        var last = TransferEventTests.Event(id, 4, "Succeeded");
        var older = TransferEventTests.Event(id, 2, "FundsReserved");
        var results = await Task.WhenAll(_store.ApplyAsync(last, default),
            _store.ApplyAsync(last, default), _store.ApplyAsync(older, default));
        Assert.Equal(2, results.Count(result => result));
        Assert.Equal((4L, "Succeeded", 2L), await ReadAsync(id));
    }

    [Fact]
    public async Task ConflictingIdentityIsNotSilentlyAcknowledged()
    {
        var id = Guid.NewGuid();
        var message = TransferEventTests.Event(id, 4, "Succeeded");
        await _store.ApplyAsync(message, default);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _store.ApplyAsync(message with { Status = "Failed" }, default));
        await Assert.ThrowsAsync<PostgresException>(() =>
            _store.ApplyAsync(message with { EventId = Guid.NewGuid() }, default));
        Assert.Equal((4L, "Succeeded", 1L), await ReadAsync(id));
    }

    [Fact]
    public async Task BrokerReplayAfterDatabaseCommitBeforeOffsetCommit()
    {
        var bootstrap = Environment.GetEnvironmentVariable("Kafka__BootstrapServers");
        var topic = Environment.GetEnvironmentVariable("Kafka__ProjectionTestTopic");
        if (string.IsNullOrEmpty(bootstrap) || string.IsNullOrEmpty(topic))
            return; // Real broker scenario is opt-in; use a fresh, one-partition test topic.

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var id = Guid.NewGuid();
        var last = TransferEventTests.Event(id, 4, "Succeeded");
        var older = TransferEventTests.Event(id, 0, "Created");
        var group = $"projection-test-{Guid.NewGuid():N}";
        using var producer = new ProducerBuilder<string, string>(new ProducerConfig
        {
            BootstrapServers = bootstrap, Acks = Acks.All, AllowAutoCreateTopics = false
        }).Build();

        foreach (var message in new[] { last, last, older })
            await producer.ProduceAsync(topic, new Message<string, string>
            {
                Key = id.ToString("D"),
                Value = JsonSerializer.Serialize(message, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            }, token);

        TopicPartitionOffset original;
        using (var first = Consumer())
        {
            first.Subscribe(topic);
            var record = first.Consume(token);
            original = record.TopicPartitionOffset;
            Assert.Equal(last.EventId, TransferEvent.Parse(record.Message.Key, record.Message.Value).EventId);
            await _store.ApplyAsync(TransferEvent.Parse(record.Message.Key, record.Message.Value), token);
            // Database commit succeeded, but the worker exits before committing the offset.
            first.Close();
        }
        Assert.Equal((4L, "Succeeded", 1L), await ReadAsync(id));

        using var restarted = Consumer();
        restarted.Subscribe(topic);
        var replay = restarted.Consume(token);
        Assert.Equal(original, replay.TopicPartitionOffset);
        var handler = new ProjectionConsumer(new ProjectionStore(_dataSource));
        await handler.HandleAsync(restarted, replay, token);
        await handler.HandleAsync(restarted, restarted.Consume(token), token);
        await handler.HandleAsync(restarted, restarted.Consume(token), token);
        var committed = Assert.Single(restarted.Committed(new[] { original.TopicPartition }, TimeSpan.FromSeconds(10)));
        Assert.Equal(original.Offset.Value + 3, committed.Offset.Value);
        Assert.Equal((4L, "Succeeded", 2L), await ReadAsync(id));
        restarted.Close();

        IConsumer<string, string> Consumer() => new ConsumerBuilder<string, string>(
            ProjectionConsumer.Configuration(bootstrap, group)).Build();
    }

    [Fact]
    public async Task DeadLetterTransactionAndTransientDatabaseRetriesPreserveOffsets()
    {
        var bootstrap = Environment.GetEnvironmentVariable("Kafka__BootstrapServers");
        var topic = Environment.GetEnvironmentVariable("Kafka__ProjectionFailureTestTopic");
        if (string.IsNullOrEmpty(bootstrap) || string.IsNullOrEmpty(topic))
            return; // Use fresh single-partition source and DLQ topics.

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        var id = Guid.NewGuid();
        var group = $"projection-failure-{Guid.NewGuid():N}";
        var deadTopic = $"{topic}.dlq";
        var transactionalId = $"{group}-worker";
        using var sourceProducer = new ProducerBuilder<string, string>(new ProducerConfig
        {
            BootstrapServers = bootstrap, Acks = Acks.All, AllowAutoCreateTopics = false
        }).Build();
        var valid = TransferEventTests.Event(id, 4, "Succeeded");
        var validJson = JsonSerializer.Serialize(valid, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        foreach (var value in new[] { "{broken", validJson, validJson, "{broken again" })
            await sourceProducer.ProduceAsync(topic, new Message<string, string>
            {
                Key = id.ToString("D"), Value = value
            }, token);

        TopicPartitionOffset original;
        using (var first = Consumer(group))
        using (var firstProducer = TransactionProducer(transactionalId))
        {
            firstProducer.InitTransactions(TimeSpan.FromSeconds(30));
            first.Subscribe(topic);
            var record = first.Consume(token);
            original = record.TopicPartitionOffset;
            Assert.Equal("{broken", record.Message.Value);
            firstProducer.BeginTransaction();
            await new DeadLetterPublisher(firstProducer, deadTopic).PublishAsync(record, token);
            firstProducer.SendOffsetsToTransaction(
                new[] { new TopicPartitionOffset(record.TopicPartition, record.Offset + 1) },
                first.ConsumerGroupMetadata, TimeSpan.FromSeconds(10));
            // Abort after staging both the publication and the source offset.
            firstProducer.AbortTransaction();
            Assert.Equal(Offset.Unset, Assert.Single(first.Committed(
                new[] { original.TopicPartition }, TimeSpan.FromSeconds(10))).Offset);
            using (var observer = DeadObserver())
                Assert.True(observer.Consume(token).IsPartitionEOF);
            first.Close();
        }

        using var restarted = Consumer(group);
        using var producer = TransactionProducer(transactionalId);
        producer.InitTransactions(TimeSpan.FromSeconds(30));
        var deadLetters = new DeadLetterPublisher(producer, deadTopic);
        restarted.Subscribe(topic);
        var replay = restarted.Consume(token);
        Assert.Equal(original, replay.TopicPartitionOffset);
        var handler = new ProjectionConsumer(_store, deadLetters);
        await handler.HandleAsync(restarted, replay, token);
        Assert.Equal(0L, await InboxCountAsync());
        Assert.Equal(original.Offset.Value + 1, Committed());

        // Sequence changes are not rolled back; fail the first two transactions.
        await ExecuteAsync("""
            CREATE SEQUENCE retry_attempt;
            CREATE FUNCTION retry_projection() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF nextval('retry_attempt') <= 2 THEN
                    RAISE EXCEPTION 'test serialization failure' USING ERRCODE = '40001';
                END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER retry_test BEFORE INSERT ON transfer_inbox
            FOR EACH ROW EXECUTE FUNCTION retry_projection();
            """);
        await handler.HandleAsync(restarted, restarted.Consume(token), token);
        Assert.Equal((4L, "Succeeded", 1L), await ReadAsync(id));
        Assert.Equal(original.Offset.Value + 2, Committed());

        await ExecuteAsync("""
            CREATE OR REPLACE FUNCTION retry_projection() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM nextval('retry_attempt');
                RAISE EXCEPTION 'test serialization failure' USING ERRCODE = '40001';
            END $$;
            """);
        var failingRecord = restarted.Consume(token);
        await Assert.ThrowsAsync<PostgresException>(() => handler.HandleAsync(restarted, failingRecord, token));
        Assert.Equal(original.Offset.Value + 2, Committed());
        Assert.Equal((4L, "Succeeded", 1L), await ReadAsync(id));
        await using (var count = _dataSource.CreateCommand("SELECT last_value FROM retry_attempt"))
            Assert.Equal(6L, (long)(await count.ExecuteScalarAsync(token))!);

        await ExecuteAsync("DROP TRIGGER retry_test ON transfer_inbox");
        await handler.HandleAsync(restarted, failingRecord, token);
        var poison = restarted.Consume(token);
        // A DLQ publication failure must not acknowledge the source.
        var unavailableConfig = DeadLetterPublisher.Configuration(bootstrap, $"{transactionalId}-missing");
        unavailableConfig.MessageTimeoutMs = 2000;
        using var unavailableProducer = new ProducerBuilder<string, string>(unavailableConfig).Build();
        unavailableProducer.InitTransactions(TimeSpan.FromSeconds(30));
        var wrongPublisher = new DeadLetterPublisher(unavailableProducer, $"{topic}.missing");
        await Assert.ThrowsAsync<ProduceException<string, string>>(() =>
            new ProjectionConsumer(_store, wrongPublisher).HandleAsync(restarted, poison, token));
        Assert.Equal(original.Offset.Value + 3, Committed());
        await handler.HandleAsync(restarted, poison, token);
        Assert.Equal(original.Offset.Value + 4, Committed());
        restarted.Close();

        using var deadConsumer = DeadObserver();
        var firstDead = deadConsumer.Consume(token);
        var secondDead = deadConsumer.Consume(token);
        Assert.False(firstDead.IsPartitionEOF);
        Assert.False(secondDead.IsPartitionEOF);
        Assert.NotEqual(firstDead.Message.Key, secondDead.Message.Key);
        Assert.True(deadConsumer.Consume(token).IsPartitionEOF);
        Assert.Equal($"{topic}:{original.Partition.Value}:{original.Offset.Value}", firstDead.Message.Key);
        Assert.Equal($"{topic}:{poison.Partition.Value}:{poison.Offset.Value}", secondDead.Message.Key);
        using var document = JsonDocument.Parse(firstDead.Message.Value);
        Assert.Equal(original.Offset.Value, document.RootElement.GetProperty("sourceOffset").GetInt64());
        Assert.Equal("{broken", document.RootElement.GetProperty("originalValue").GetString());
        deadConsumer.Close();

        IConsumer<string, string> Consumer(string groupId) => new ConsumerBuilder<string, string>(
            ProjectionConsumer.Configuration(bootstrap, groupId)).Build();
        IProducer<string, string> TransactionProducer(string producerId) =>
            new ProducerBuilder<string, string>(DeadLetterPublisher.Configuration(bootstrap, producerId)).Build();
        IConsumer<string, string> DeadObserver()
        {
            var config = ProjectionConsumer.Configuration(bootstrap, $"dead-test-{Guid.NewGuid():N}");
            config.EnablePartitionEof = true;
            var observer = new ConsumerBuilder<string, string>(config).Build();
            observer.Assign(new TopicPartitionOffset(deadTopic, new Partition(0), Offset.Beginning));
            return observer;
        }
        long Committed() => Assert.Single(restarted.Committed(new[] { original.TopicPartition },
            TimeSpan.FromSeconds(10))).Offset.Value;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var command = _dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<long> InboxCountAsync()
    {
        await using var command = _dataSource.CreateCommand("SELECT count(*) FROM transfer_inbox");
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<(long Version, string Status, long Count)> ReadAsync(Guid id)
    {
        await using var command = _dataSource.CreateCommand("""
            SELECT transfer_version, status, (SELECT count(*) FROM transfer_inbox WHERE transfer_id = @id)
            FROM transfer_status_projection WHERE transfer_id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2));
    }
}
