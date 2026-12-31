using System.Text.Json;
using Confluent.Kafka;
using Npgsql;

namespace TransferProjection.Worker;

public sealed class ProjectionConsumer(ProjectionStore store, DeadLetterPublisher? deadLetters = null)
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
        TransferEvent message;
        try
        {
            message = TransferEvent.Parse(record.Message.Key, record.Message.Value);
        }
        catch (Exception exception) when (deadLetters is not null &&
            exception is JsonException or InvalidDataException)
        {
            // Only invalid wire messages go to DLQ. Database/integrity errors must stop processing.
            await deadLetters.PublishAsync(record, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            consumer.Commit(record);
            Console.Error.WriteLine($"Invalid event quarantined at {record.TopicPartitionOffset}.");
            return;
        }

        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await store.ApplyAsync(message, cancellationToken);
                break;
            }
            catch (NpgsqlException exception) when (exception.IsTransient && attempt < 3)
            {
                Console.Error.WriteLine($"Projection database retry {attempt} at {record.TopicPartitionOffset}.");
                await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), cancellationToken);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        // An exception here stops the consumer; no later offset can skip this record.
        consumer.Commit(record);
    }
}
