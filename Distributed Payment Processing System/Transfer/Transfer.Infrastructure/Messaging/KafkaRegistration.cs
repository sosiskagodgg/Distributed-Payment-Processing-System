using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;

namespace Transfer.Infrastructure.Messaging;

public static class KafkaRegistration
{
    public static IServiceCollection AddTransferKafka(this IServiceCollection services,
        string bootstrapServers, string topic, int batchSize)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bootstrapServers);
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(batchSize, 1000);

        services.AddSingleton(new TransferKafkaOptions(topic, batchSize));
        services.AddSingleton<IProducer<string, string>>(_ =>
            new ProducerBuilder<string, string>(new ProducerConfig
            {
                BootstrapServers = bootstrapServers,
                Acks = Acks.All,
                EnableIdempotence = true,
                MessageTimeoutMs = 10000,
                AllowAutoCreateTopics = false
            }).Build());
        services.AddSingleton<ITransferEventPublisher, KafkaTransferEventPublisher>();
        services.AddScoped<TransferOutboxRelay>();
        return services;
    }
}
