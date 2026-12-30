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
