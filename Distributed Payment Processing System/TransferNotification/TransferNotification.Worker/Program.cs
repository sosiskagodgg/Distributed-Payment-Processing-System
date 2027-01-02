using Confluent.Kafka;
using RabbitMQ.Client;
using TransferNotification.Worker;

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

var factory = new ConnectionFactory
{
    Uri = new Uri(Required("RabbitMq__Uri")),
    AutomaticRecoveryEnabled = false,
    RequestedConnectionTimeout = TimeSpan.FromSeconds(10)
};
var queue = Environment.GetEnvironmentVariable("RabbitMq__Queue") ?? "transfer.notifications.v1";
var group = Environment.GetEnvironmentVariable("Kafka__NotificationGroupId") ?? "transfer-notifications-v1";
var topic = Environment.GetEnvironmentVariable("Kafka__Topic") ?? "transfer.status.v1";
using var consumer = new ConsumerBuilder<string, string>(
    NotificationRelay.Configuration(Required("Kafka__BootstrapServers"), group)).Build();

try
{
    await using var connection = await factory.CreateConnectionAsync(cancellation.Token);
    await using var channel = await connection.CreateChannelAsync(
        NotificationRelay.ConfirmChannelOptions(), cancellation.Token);
    var relay = new NotificationRelay(channel, queue);
    await relay.DeclareQueueAsync(cancellation.Token);
    consumer.Subscribe(topic);
    Console.WriteLine("Transfer notification relay started.");
    while (!cancellation.IsCancellationRequested)
    {
        var record = consumer.Consume(cancellation.Token);
        await relay.HandleAsync(consumer, record, cancellation.Token);
    }
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
}
finally
{
    consumer.Close();
}
