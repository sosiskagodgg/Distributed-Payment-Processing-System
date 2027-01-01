using Confluent.Kafka;
using Npgsql;
using TransferProjection.Worker;

static string Required(string name) =>
    Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? value : throw new InvalidOperationException($"Set {name}.");

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, args) =>
{
    args.Cancel = true;
    cancellation.Cancel();
};
using var sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(
    System.Runtime.InteropServices.PosixSignal.SIGTERM, context =>
    {
        context.Cancel = true;
        cancellation.Cancel();
    });

await using var dataSource = NpgsqlDataSource.Create(Required("ConnectionStrings__ProjectionDatabase"));
var store = new ProjectionStore(dataSource);
var bootstrap = Required("Kafka__BootstrapServers");
var group = Environment.GetEnvironmentVariable("Kafka__GroupId") ?? "transfer-projection-v1";
var topic = Environment.GetEnvironmentVariable("Kafka__Topic") ?? "transfer.status.v1";
var deadLetterTopic = Environment.GetEnvironmentVariable("Kafka__DeadLetterTopic") ?? $"{topic}.dlq";
if (deadLetterTopic == topic)
    throw new InvalidOperationException("The dead-letter topic must differ from the source.");

var transactionalId = Required("Kafka__TransactionalId");
using var producer = new ProducerBuilder<string, string>(
    DeadLetterPublisher.Configuration(bootstrap, transactionalId)).Build();
using var consumer = new ConsumerBuilder<string, string>(ProjectionConsumer.Configuration(bootstrap, group)).Build();

try
{
    await store.InitializeAsync(cancellation.Token);
    producer.InitTransactions(TimeSpan.FromSeconds(30));
    consumer.Subscribe(topic);
    var handler = new ProjectionConsumer(store, new DeadLetterPublisher(producer, deadLetterTopic));
    Console.WriteLine("Transfer status projection started.");
    while (!cancellation.IsCancellationRequested)
    {
        var record = consumer.Consume(cancellation.Token);
        await handler.HandleAsync(consumer, record, cancellation.Token);
    }
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
}
finally
{
    consumer.Close();
}
