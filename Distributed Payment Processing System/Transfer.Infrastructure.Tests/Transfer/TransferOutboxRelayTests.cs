using Microsoft.EntityFrameworkCore;
using Transfer.Infrastructure.Messaging;
using Transfer.Infrastructure.Persistence.Outbox;
using Transfer.Infrastructure.Persistence.Repositories;

namespace Transfer.Infrastructure.Tests.Transfer;

public sealed class TransferOutboxRelayTests : PostgresTestBase
{
    [Fact]
    public async Task BrokerFailureLeavesEventPendingAndLaterBatchPublishesSameEvent()
    {
        await using var context = CreateDbContext();
        var transfer = GetTransfer();
        var repository = new TransferRepository(context, TimeProvider.System);
        await repository.CreateOrGetAsync(transfer);
        transfer.StartProcessing(CreatedAt.AddSeconds(1));
        await repository.UpdateAsync(transfer);
        var publisher = new RecordingPublisher { Fail = true };
        var relay = new TransferOutboxRelay(new TransferOutboxStore(context, TimeProvider.System), publisher);

        await Assert.ThrowsAsync<TimeoutException>(() => relay.PublishBatchAsync(100));
        Assert.Equal(2, await context.Outbox.CountAsync(row => row.PublishedAt == null));
        var attempted = Assert.Single(publisher.Attempts);

        publisher.Fail = false;
        await using var restarted = CreateDbContext();
        var restartedRelay = new TransferOutboxRelay(new TransferOutboxStore(restarted, TimeProvider.System), publisher);
        Assert.Equal(1, await restartedRelay.PublishBatchAsync(1));
        Assert.Equal(attempted, publisher.Attempts[1]);
        Assert.Equal(1, await restarted.Outbox.CountAsync(row => row.PublishedAt == null));
        Assert.Equal(1, await restartedRelay.PublishBatchAsync(1));
        Assert.Equal(0, await restartedRelay.PublishBatchAsync(1));
        Assert.Equal(new[] { "Created", "Created", "Processing" }, publisher.Attempts.Select(e => e.Status));
        Assert.All(publisher.Attempts, e =>
        {
            Assert.Equal(1, e.SchemaVersion);
            Assert.Equal(transfer.Id.Value, e.TransferId);
        });
    }

    [Fact]
    public async Task AcknowledgedEventIsRetriedWithSameIdWhenDatabaseMarkFails()
    {
        await using var context = CreateDbContext();
        await new TransferRepository(context, TimeProvider.System).CreateOrGetAsync(GetTransfer());
        await context.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "TransferOutbox" ADD CONSTRAINT "reject_mark" CHECK ("PublishedAt" IS NULL)""");
        var publisher = new RecordingPublisher();
        var relay = new TransferOutboxRelay(new TransferOutboxStore(context, TimeProvider.System), publisher);
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => relay.PublishBatchAsync(100));
        Assert.Null((await context.Outbox.AsNoTracking().SingleAsync()).PublishedAt);
        var acknowledged = Assert.Single(publisher.Attempts);

        await context.Database.ExecuteSqlRawAsync("""ALTER TABLE "TransferOutbox" DROP CONSTRAINT "reject_mark" """);
        await using var restarted = CreateDbContext();
        var restartedRelay = new TransferOutboxRelay(new TransferOutboxStore(restarted, TimeProvider.System), publisher);
        Assert.Equal(1, await restartedRelay.PublishBatchAsync(100));
        Assert.Equal(acknowledged, publisher.Attempts[1]);
        Assert.NotNull((await restarted.Outbox.AsNoTracking().SingleAsync()).PublishedAt);
    }

    private sealed class RecordingPublisher : ITransferEventPublisher
    {
        public bool Fail { get; set; }
        public List<TransferStatusChangedEvent> Attempts { get; } = [];

        public Task PublishAsync(TransferStatusChangedEvent message, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Attempts.Add(message);
            if (Fail)
                throw new TimeoutException("Broker acknowledgement was not received.");
            return Task.CompletedTask;
        }
    }
}
