using Confluent.Kafka;

namespace TransferProjection.Worker;

public sealed class ProjectionConsumer(ProjectionStore store)
{
    public static ConsumerConfig Configuration(string bootstrapServers, string groupId) => new()
    {
        BootstrapServers = bootstrapServers,
        GroupId = groupId,
        EnableAutoCommit = false,
        EnableAutoOffsetStore = false,
        AutoOffsetReset = AutoOffsetReset.Earliest,
        AllowAutoCreateTopics = false
    };

    public async Task HandleAsync(IConsumer<string, string> consumer,
        ConsumeResult<string, string> record, CancellationToken cancellationToken)
    {
        var message = TransferEvent.Parse(record.Message.Key, record.Message.Value);
        await store.ApplyAsync(message, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        // An exception here stops the consumer; no later offset can skip this record.
        consumer.Commit(record);
    }
}
