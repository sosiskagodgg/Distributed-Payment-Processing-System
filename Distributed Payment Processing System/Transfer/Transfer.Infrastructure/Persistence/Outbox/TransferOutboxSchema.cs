using Microsoft.EntityFrameworkCore;

namespace Transfer.Infrastructure.Persistence.Outbox;

public static class TransferOutboxSchema
{
    // EnsureCreated does not add tables to existing databases. Upgrade the
    // earlier local demo schema without deleting transfer history.
    public static async Task EnsureCreatedAsync(TransferDbContext context, CancellationToken cancellationToken = default)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await context.Database.ExecuteSqlRawAsync(
            """
            SELECT pg_advisory_xact_lock(601202628);
            CREATE TABLE IF NOT EXISTS "TransferOutbox" (
                "EventId" uuid NOT NULL PRIMARY KEY,
                "TransferId" uuid NOT NULL,
                "TransferVersion" bigint NOT NULL,
                "Status" character varying(32) NOT NULL,
                "OccurredAt" timestamp with time zone NOT NULL,
                "PublishedAt" timestamp with time zone NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_TransferOutbox_TransferId_TransferVersion"
                ON "TransferOutbox" ("TransferId", "TransferVersion");
            CREATE INDEX IF NOT EXISTS "IX_TransferOutbox_OccurredAt_TransferVersion_EventId"
                ON "TransferOutbox" ("OccurredAt", "TransferVersion", "EventId")
                WHERE "PublishedAt" IS NULL;
            """, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
