using System.Text.Json;
using Confluent.Kafka;

namespace Transfer.Infrastructure.Messaging;

public sealed class KafkaTransferEventPublisher(
    IProducer<string, string> producer,
    TransferKafkaOptions options) : ITransferEventPublisher
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task PublishAsync(TransferStatusChangedEvent message, CancellationToken cancellationToken)
    {
        var result = await producer.ProduceAsync(options.Topic, new Message<string, string>
        {
            Key = message.TransferId.ToString("D"),
            Value = JsonSerializer.Serialize(message, JsonOptions)
        }, cancellationToken);

        if (result.Status != PersistenceStatus.Persisted)
            throw new InvalidOperationException("Kafka did not acknowledge persistence of the transfer event.");
    }
}

public sealed record TransferKafkaOptions(string Topic, int BatchSize);
