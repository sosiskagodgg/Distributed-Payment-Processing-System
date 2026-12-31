using System.Text.Json;
using Confluent.Kafka;

namespace TransferProjection.Worker;

public sealed class DeadLetterPublisher(IProducer<string, string> producer, string topic)
{
    public async Task PublishAsync(ConsumeResult<string, string> record, CancellationToken cancellationToken)
    {
        if (record.Topic == topic)
            throw new InvalidOperationException("The dead-letter topic must differ from the source.");

        var sourceId = $"{record.Topic}:{record.Partition.Value}:{record.Offset.Value}";
        var envelope = JsonSerializer.Serialize(new
        {
            sourceTopic = record.Topic,
            sourcePartition = record.Partition.Value,
            sourceOffset = record.Offset.Value,
            reason = "invalid_transfer_event",
            originalKey = record.Message.Key,
            originalValue = record.Message.Value
        });

        var result = await producer.ProduceAsync(topic, new Message<string, string>
        {
            Key = sourceId,
            Value = envelope
        }, cancellationToken);
        if (result.Status != PersistenceStatus.Persisted)
            throw new IOException("Dead-letter publication was not confirmed.");
    }

    public static ProducerConfig Configuration(string bootstrapServers) => new()
    {
        BootstrapServers = bootstrapServers,
        Acks = Acks.All,
        EnableIdempotence = true,
        AllowAutoCreateTopics = false,
        MessageTimeoutMs = 10000
    };
}
