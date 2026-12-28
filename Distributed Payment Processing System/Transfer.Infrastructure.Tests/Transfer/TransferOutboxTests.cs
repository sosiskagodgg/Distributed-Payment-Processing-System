using Microsoft.EntityFrameworkCore;
using Transfer.Domain.Transfers;
using Transfer.Infrastructure.Common;
using Transfer.Infrastructure.Persistence.Outbox;
using Transfer.Infrastructure.Persistence.Repositories;

namespace Transfer.Infrastructure.Tests.Transfer;

public sealed class TransferOutboxTests : PostgresTestBase
{
    [Fact]
    public async Task CreatedAndChangedStatusesHaveDurableEventsWithStableIds()
    {
        var transfer = GetTransfer();
        var now = CreatedAt.AddMinutes(1);
        await using (var context = CreateDbContext())
        {
            var repository = new TransferRepository(context, new FixedTimeProvider(now));
            await repository.CreateOrGetAsync(transfer);
            transfer.StartProcessing(now);
            await repository.UpdateAsync(transfer);
            await repository.UpdateAsync(transfer); // Version changed, status did not.
            transfer.Reject("insufficient_funds", now);
            await repository.UpdateAsync(transfer);
        }

        await using var reloaded = CreateDbContext();
        var store = new TransferOutboxStore(reloaded, new FixedTimeProvider(now.AddMinutes(1)));
        var events = await store.ReadPendingAsync(100);
        Assert.Equal(new[] { "Created", "Processing", "Rejected" }, events.Select(e => e.Status));
        Assert.Equal(new long[] { 0, 1, 3 }, events.Select(e => e.TransferVersion));
        Assert.All(events, e => Assert.Equal(transfer.Id.Value, e.TransferId));
        Assert.Equal(3, events.Select(e => e.EventId).Distinct().Count());
        Assert.All(events, e => Assert.Null(e.PublishedAt));
        var repeat = await store.ReadPendingAsync(100);
        Assert.Equal(events.Select(e => e.EventId), repeat.Select(e => e.EventId));

        var first = events[0];
        await store.MarkPublishedAsync(first.EventId);
        await using var restarted = CreateDbContext();
        var restartedStore = new TransferOutboxStore(restarted, new FixedTimeProvider(now.AddMinutes(2)));
        await restartedStore.MarkPublishedAsync(first.EventId);
        var acknowledged = await restarted.Outbox.SingleAsync(e => e.EventId == first.EventId);
        Assert.Equal(now.AddMinutes(1), acknowledged.PublishedAt);
        Assert.Equal(events.Skip(1).Select(e => e.EventId),
            (await restartedStore.ReadPendingAsync(100)).Select(e => e.EventId));
        Assert.Single(await restartedStore.ReadPendingAsync(1));
    }

    [Fact]
    public async Task DuplicateRequestLeavesOnlyOriginalCreatedEvent()
    {
        var transfer = GetTransfer();
        await using var first = CreateDbContext();
        await new TransferRepository(first, TimeProvider.System).CreateOrGetAsync(transfer);

        var retry = GetTransfer(senderAccountId: transfer.SenderAccountId,
            idempotencyKey: transfer.IdempotencyKey);
        await using var second = CreateDbContext();
        var result = await new TransferRepository(second, TimeProvider.System).CreateOrGetAsync(retry);
        Assert.False(result.WasCreated);
        Assert.Equal(transfer.Id, result.Transfer.Id);
        await second.SaveChangesAsync();

        await using var verify = CreateDbContext();
        Assert.Equal(transfer.Id.Value, (await verify.Outbox.SingleAsync()).TransferId);
        Assert.Equal(transfer.Id, (await verify.Transfers.SingleAsync()).Id);
    }

    [Fact]
    public async Task OutboxInsertFailureRollsBackTransferCreation()
    {
        await using var context = CreateDbContext();
        await context.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "TransferOutbox" ADD CONSTRAINT "reject_created" CHECK ("Status" <> 'Created')""");
        await Assert.ThrowsAsync<DbUpdateException>(
            () => new TransferRepository(context, TimeProvider.System).CreateOrGetAsync(GetTransfer()));

        await using var verify = CreateDbContext();
        Assert.Empty(await verify.Transfers.ToListAsync());
        Assert.Empty(await verify.Outbox.ToListAsync());
    }

    [Fact]
    public async Task OutboxInsertFailureRollsBackStatusChange()
    {
        var transfer = GetTransfer();
        var now = CreatedAt.AddMinutes(1);
        await using var context = CreateDbContext();
        var repository = new TransferRepository(context, new FixedTimeProvider(now));
        await repository.CreateOrGetAsync(transfer);
        await context.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "TransferOutbox" ADD CONSTRAINT "reject_processing" CHECK ("Status" <> 'Processing')""");
        transfer.StartProcessing(now);
        await Assert.ThrowsAsync<DbUpdateException>(() => repository.UpdateAsync(transfer));

        await using var verify = CreateDbContext();
        var persisted = await verify.Transfers.SingleAsync();
        Assert.Equal(TransferStatus.Created, persisted.Status);
        Assert.Equal(0, persisted.Version);
        Assert.Equal("Created", (await verify.Outbox.SingleAsync()).Status);
    }

    [Fact]
    public async Task ConflictingTransitionsLeaveOnlyWinningEvent()
    {
        var transfer = GetTransfer();
        var now = CreatedAt.AddMinutes(1);
        await using var first = CreateDbContext();
        var winnerRepo = new TransferRepository(first, new FixedTimeProvider(now));
        await winnerRepo.CreateOrGetAsync(transfer);
        await using var second = CreateDbContext();
        var staleRepo = new TransferRepository(second, new FixedTimeProvider(now));
        var stale = (await staleRepo.GetByIdAsync(transfer.Id))!;

        transfer.StartProcessing(now);
        await winnerRepo.UpdateAsync(transfer);
        stale.Cancel(now);
        await Assert.ThrowsAsync<InfrastructureException>(() => staleRepo.UpdateAsync(stale));

        await using var verify = CreateDbContext();
        Assert.Equal(TransferStatus.Processing, (await verify.Transfers.SingleAsync()).Status);
        Assert.Equal(new[] { "Created", "Processing" },
            await verify.Outbox.OrderBy(e => e.TransferVersion).Select(e => e.Status).ToArrayAsync());
    }

    [Fact]
    public async Task SchemaUpgradeKeepsExistingTransfersAndCanRunTwice()
    {
        var existing = GetTransfer();
        await SeedAsync(existing);
        await using var context = CreateDbContext();
        await context.Database.ExecuteSqlRawAsync("""DROP TABLE "TransferOutbox" """);
        await TransferOutboxSchema.EnsureCreatedAsync(context);
        await TransferOutboxSchema.EnsureCreatedAsync(context);
        Assert.Single(await context.Transfers.ToListAsync());
        Assert.Empty(await context.Outbox.ToListAsync());

        var newTransfer = GetTransfer();
        await new TransferRepository(context, TimeProvider.System).CreateOrGetAsync(newTransfer);
        Assert.Equal(newTransfer.Id.Value, (await context.Outbox.SingleAsync()).TransferId);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
