using Npgsql;

namespace TransferProjection.Worker;

public sealed class ProjectionStore(NpgsqlDataSource dataSource)
{
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        // Keep concurrent initializers from racing PostgreSQL catalog writes.
        await using var command = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(631799140);
            CREATE TABLE IF NOT EXISTS transfer_inbox (
                event_id uuid PRIMARY KEY,
                transfer_id uuid NOT NULL,
                transfer_version bigint NOT NULL CHECK (transfer_version >= 0),
                status text NOT NULL,
                occurred_at timestamptz NOT NULL,
                UNIQUE (transfer_id, transfer_version)
            );
            CREATE TABLE IF NOT EXISTS transfer_status_projection (
                transfer_id uuid PRIMARY KEY,
                transfer_version bigint NOT NULL CHECK (transfer_version >= 0),
                status text NOT NULL,
                occurred_at timestamptz NOT NULL
            );
            """, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    // True means a new event was recorded, even if a newer status is already projected.
    public async Task<bool> ApplyAsync(TransferEvent message, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using var insert = Command("""
            INSERT INTO transfer_inbox (event_id, transfer_id, transfer_version, status, occurred_at)
            VALUES (@event, @transfer, @version, @status, @occurred)
            ON CONFLICT (event_id) DO NOTHING;
            """);
        if (await insert.ExecuteNonQueryAsync(cancellationToken) == 0)
        {
            // A reused EventId with a different payload is a contract violation, not a replay.
            await using var existing = Command("""
                SELECT EXISTS (
                    SELECT 1 FROM transfer_inbox WHERE event_id = @event
                    AND transfer_id = @transfer AND transfer_version = @version
                    AND status = @status AND occurred_at = @occurred
                );
                """);
            if (await existing.ExecuteScalarAsync(cancellationToken) is not true)
                throw new InvalidDataException("Conflicting transfer event identity.");

            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        await using var project = Command("""
            INSERT INTO transfer_status_projection (transfer_id, transfer_version, status, occurred_at)
            VALUES (@transfer, @version, @status, @occurred)
            ON CONFLICT (transfer_id) DO UPDATE
                SET transfer_version = EXCLUDED.transfer_version,
                    status = EXCLUDED.status, occurred_at = EXCLUDED.occurred_at
            WHERE transfer_status_projection.transfer_version < EXCLUDED.transfer_version;
            """);
        await project.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;

        NpgsqlCommand Command(string sql)
        {
            var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("event", message.EventId);
            command.Parameters.AddWithValue("transfer", message.TransferId);
            command.Parameters.AddWithValue("version", message.TransferVersion);
            command.Parameters.AddWithValue("status", message.Status);
            command.Parameters.AddWithValue("occurred", message.OccurredAt.ToUniversalTime());
            return command;
        }
    }
}
