using System.Text.Json;
using Confluent.Kafka;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using TransferNotification.Worker;

namespace TransferNotification.Tests;

public sealed class NotificationRelayTests
{
    [Theory]
    [InlineData("Created", false)]
    [InlineData("Processing", false)]
    [InlineData("FundsReserved", false)]
    [InlineData("FundsDebited", false)]
    [InlineData("CompensationPending", false)]
    [InlineData("Succeeded", true)]
    [InlineData("Failed", true)]
    [InlineData("Rejected", true)]
    [InlineData("Cancelled", true)]
    public void OnlyTerminalStatesAreNotifications(string status, bool expected)
    {
        var message = Event(status);
        Assert.Equal(expected, TransferEvent.Parse(message.TransferId.ToString("D"),
            JsonSerializer.Serialize(message, new JsonSerializerOptions(JsonSerializerDefaults.Web))).IsTerminal);
    }

    [Fact]
    public void InvalidKeyOrUnknownStatusIsNotSilentlySkipped()
    {
        var message = Event("Unknown");
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Assert.Throws<InvalidDataException>(() => TransferEvent.Parse(message.TransferId.ToString("D"),
            JsonSerializer.Serialize(message, options)));
        Assert.Throws<InvalidDataException>(() => TransferEvent.Parse(Guid.NewGuid().ToString("D"),
            JsonSerializer.Serialize(message with { Status = "Succeeded" }, options)));
    }

    [Fact]
    public async Task BrokerConfirmationPrecedesOffsetAndReplayKeepsTheSameMessageId()
    {
        var bootstrap = Environment.GetEnvironmentVariable("Kafka__BootstrapServers");
        var topic = Environment.GetEnvironmentVariable("Kafka__NotificationTestTopic");
        var rabbitUri = Environment.GetEnvironmentVariable("RabbitMq__TestUri");
        if (string.IsNullOrEmpty(bootstrap) || string.IsNullOrEmpty(topic) || string.IsNullOrEmpty(rabbitUri))
            return;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        var group = $"notification-test-{Guid.NewGuid():N}";
        var queue = $"notification-test-{Guid.NewGuid():N}";
        var factory = new ConnectionFactory { Uri = new Uri(rabbitUri), AutomaticRecoveryEnabled = false };
        await using var connection = await factory.CreateConnectionAsync(ct);
        await using var channel = await connection.CreateChannelAsync(NotificationRelay.ConfirmChannelOptions(), ct);
        var relay = new NotificationRelay(channel, queue);
        await relay.DeclareQueueAsync(ct);

        try
        {
            var terminal = Event("Succeeded") with { TransferVersion = 4 };
            var intermediate = Event("FundsDebited") with { TransferId = terminal.TransferId, TransferVersion = 3 };
            var rejected = Event("Rejected");
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            using var producer = new ProducerBuilder<string, string>(new ProducerConfig
            {
                BootstrapServers = bootstrap, Acks = Acks.All, EnableIdempotence = true
            }).Build();
            var partition = new TopicPartition(topic, new Partition(0));
            foreach (var message in new[] { intermediate, terminal, rejected })
                await producer.ProduceAsync(partition, new Message<string, string>
                {
                    Key = message.TransferId.ToString("D"), Value = JsonSerializer.Serialize(message, options)
                }, ct);

            IConsumer<string, string> Consumer()
            {
                var consumer = new ConsumerBuilder<string, string>(NotificationRelay.Configuration(bootstrap, group)).Build();
                consumer.Subscribe(topic);
                return consumer;
            }

            async Task AssertDelivery(TransferEvent expected)
            {
                var delivery = await channel.BasicGetAsync(queue, autoAck: false, cancellationToken: ct);
                Assert.NotNull(delivery);
                Assert.Equal(expected.EventId.ToString("D"), delivery.BasicProperties.MessageId);
                Assert.Equal("transfer.completed.v1", delivery.BasicProperties.Type);
                Assert.True(delivery.BasicProperties.Persistent);
                Assert.Equal(expected, JsonSerializer.Deserialize<TransferEvent>(delivery.Body.Span, options));
                await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, cancellationToken: ct);
            }

            Offset committed;
            using (var consumer = Consumer())
            {
                var record = consumer.Consume(ct);
                await relay.HandleAsync(consumer, record, ct);
                Assert.Null(await channel.BasicGetAsync(queue, autoAck: true, cancellationToken: ct));
                record = consumer.Consume(ct);
                // Simulate process loss immediately after RabbitMQ confirmed but before Kafka commit.
                await relay.ForwardAsync(record, ct);
                await AssertDelivery(terminal);
                committed = consumer.Committed([partition], TimeSpan.FromSeconds(5)).Single().Offset;
                Assert.Equal(record.Offset, committed);
                consumer.Close();
            }

            using (var consumer = Consumer())
            {
                var record = consumer.Consume(ct);
                Assert.Equal(committed, record.Offset);
                await relay.HandleAsync(consumer, record, ct);
                await AssertDelivery(terminal); // duplicate, same stable identifier
                record = consumer.Consume(ct);
                await channel.QueueDeleteAsync(queue, ifUnused: false, ifEmpty: true, cancellationToken: ct);
                // Mandatory publishing without a route is returned even if the broker acknowledges it.
                await Assert.ThrowsAsync<PublishReturnException>(() => relay.HandleAsync(consumer, record, ct));
                committed = consumer.Committed([partition], TimeSpan.FromSeconds(5)).Single().Offset;
                Assert.Equal(record.Offset, committed);
                consumer.Close();
            }

            await relay.DeclareQueueAsync(ct);
            using (var consumer = Consumer())
            {
                var record = consumer.Consume(ct);
                Assert.Equal(committed, record.Offset);
                await relay.HandleAsync(consumer, record, ct);
                await AssertDelivery(rejected);
                Assert.Equal(record.Offset.Value + 1,
                    consumer.Committed([partition], TimeSpan.FromSeconds(5)).Single().Offset.Value);
                Assert.Null(await channel.BasicGetAsync(queue, autoAck: true, cancellationToken: ct));
                consumer.Close();
            }
        }
        finally
        {
            await channel.QueueDeleteAsync(queue, ifUnused: false, ifEmpty: false, cancellationToken: CancellationToken.None);
        }
    }

    private static TransferEvent Event(string status) =>
        new(1, Guid.NewGuid(), Guid.NewGuid(), 0, status, DateTimeOffset.UtcNow);
}
