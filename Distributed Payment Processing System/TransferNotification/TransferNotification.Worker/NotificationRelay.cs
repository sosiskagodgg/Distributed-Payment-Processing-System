using System.Text.Json;
using Confluent.Kafka;
using RabbitMQ.Client;

namespace TransferNotification.Worker;

public sealed class NotificationRelay(IChannel channel, string queue)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static ConsumerConfig Configuration(string bootstrap, string group) => new()
    {
        BootstrapServers = bootstrap,
        GroupId = group,
        IsolationLevel = IsolationLevel.ReadCommitted,
        EnableAutoCommit = false,
        EnableAutoOffsetStore = false,
        AutoOffsetReset = AutoOffsetReset.Earliest,
        AllowAutoCreateTopics = false
    };

    // The channel must have publisher confirmations and confirmation tracking enabled.
    public static CreateChannelOptions ConfirmChannelOptions() => new(
        publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true);

    public Task DeclareQueueAsync(CancellationToken cancellationToken) =>
        channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
            arguments: null, cancellationToken: cancellationToken);

    public async Task ForwardAsync(ConsumeResult<string, string> record, CancellationToken cancellationToken)
    {
        var message = TransferEvent.Parse(record.Message.Key, record.Message.Value);
        if (!message.IsTerminal)
            return;

        var properties = new BasicProperties
        {
            Persistent = true,
            ContentType = "application/json",
            MessageId = message.EventId.ToString("D"),
            Type = "transfer.completed.v1"
        };

        // A nack, mandatory return, connection loss or timeout must prevent the Kafka commit.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await channel.BasicPublishAsync(exchange: "", routingKey: queue, mandatory: true,
            basicProperties: properties, body: JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions),
            cancellationToken: timeout.Token);
    }

    public async Task HandleAsync(IConsumer<string, string> consumer,
        ConsumeResult<string, string> record, CancellationToken cancellationToken)
    {
        await ForwardAsync(record, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        // RabbitMQ and Kafka do not share a transaction. Replay may duplicate a confirmed message.
        consumer.Commit(record);
    }
}
