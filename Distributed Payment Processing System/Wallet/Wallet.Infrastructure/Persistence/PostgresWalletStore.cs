using System.Data;
using Npgsql;
using Wallet.Domain.Accounts;

namespace Wallet.Infrastructure.Persistence;

public sealed class PostgresWalletStore(NpgsqlDataSource dataSource)
{
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        using var stream = typeof(PostgresWalletStore).Assembly
            .GetManifestResourceStream("Wallet.Infrastructure.Persistence.Schema.sql")
            ?? throw new InvalidOperationException("Wallet schema is missing.");
        using var reader = new StreamReader(stream);
        await using var command = dataSource.CreateCommand(await reader.ReadToEndAsync(cancellationToken));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task CreateAccountAsync(Guid accountId, string currency, CancellationToken cancellationToken = default)
    {
        var account = new WalletAccount(accountId, currency);
        await using var command = dataSource.CreateCommand("""
            INSERT INTO wallet_accounts (id, currency, balance, reserved_balance)
            VALUES (@id, @currency, 0, 0)
            ON CONFLICT (id) DO NOTHING
            """);
        command.Parameters.AddWithValue("id", account.Id);
        command.Parameters.AddWithValue("currency", account.Currency);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
        {
            var existing = await GetBalanceAsync(account.Id, cancellationToken);
            if (existing?.Currency != account.Currency)
                throw new WalletOperationException("account_conflict", "Счёт уже существует с другой валютой.");
        }
    }

    public async Task<WalletBalance?> GetBalanceAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT currency, balance, reserved_balance FROM wallet_accounts WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", accountId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new WalletBalance(accountId, reader.GetString(0), reader.GetDecimal(1), reader.GetDecimal(2))
            : null;
    }

    public Task<WalletOperation> ReserveAsync(Guid accountId, Guid operationId, decimal amount, string currency,
        CancellationToken cancellationToken = default) =>
        ApplyAsync(accountId, operationId, account => account.Reserve(operationId, amount, currency), cancellationToken);

    public Task<WalletOperation> DebitAsync(Guid accountId, Guid operationId,
        CancellationToken cancellationToken = default) =>
        ApplyAsync(accountId, operationId, account => account.Debit(operationId), cancellationToken);

    public Task<WalletOperation> ReleaseAsync(Guid accountId, Guid operationId,
        CancellationToken cancellationToken = default) =>
        ApplyAsync(accountId, operationId, account => account.Release(operationId), cancellationToken);

    public async Task<WalletOperation> CreditAsync(Guid accountId, Guid operationId, decimal amount, string currency,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await LockCreditAsync(connection, transaction, accountId, operationId, cancellationToken);

        await using (var check = new NpgsqlCommand("""
            SELECT 1 FROM wallet_cancelled_credits WHERE account_id = @id AND operation_id = @operation
            """, connection, transaction))
        {
            check.Parameters.AddWithValue("id", accountId);
            check.Parameters.AddWithValue("operation", operationId);
            if (await check.ExecuteScalarAsync(cancellationToken) is not null)
                throw new WalletOperationException("credit_cancelled", "Зачисление отменено компенсацией.");
        }

        var account = await LoadForUpdateAsync(connection, transaction, accountId, cancellationToken);
        var previous = account.FindOperation(operationId);
        var operation = account.Credit(operationId, amount, currency);
        if (operation != previous)
            await SaveAsync(connection, transaction, account, operation, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return operation;
    }

    // Both accounts belong to Wallet. In one local transaction either observe the
    // committed recipient credit, or permanently fence that credit and refund the debit.
    public async Task<WalletOperation> CompensateAsync(Guid senderId, Guid recipientId, Guid operationId,
        decimal amount, string currency, CancellationToken cancellationToken = default)
    {
        if (senderId == Guid.Empty || recipientId == Guid.Empty || senderId == recipientId || operationId == Guid.Empty)
            throw new ArgumentException("Некорректные идентификаторы компенсации.");

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await LockCreditAsync(connection, transaction, recipientId, operationId, cancellationToken);
        var sender = await LoadForUpdateAsync(connection, transaction, senderId, cancellationToken);
        var debit = sender.FindOperation(operationId);
        if (debit is null || debit.Amount != amount || !string.Equals(sender.Currency, currency, StringComparison.OrdinalIgnoreCase)
            || debit.Status is not (WalletOperationStatus.Debited or WalletOperationStatus.Refunded))
            throw new WalletOperationException("operation_conflict", "Компенсация не соответствует списанию.");

        // A refunded debit is bound to the initial compensation's exact recipient.
        await using (var binding = new NpgsqlCommand("""
            SELECT account_id FROM wallet_cancelled_credits
            WHERE sender_account_id = @sender AND operation_id = @operation
            """, connection, transaction))
        {
            binding.Parameters.AddWithValue("sender", senderId);
            binding.Parameters.AddWithValue("operation", operationId);
            var priorRecipient = await binding.ExecuteScalarAsync(cancellationToken);
            if ((priorRecipient is Guid prior && prior != recipientId)
                || (debit.Status == WalletOperationStatus.Refunded && priorRecipient is null))
                throw new WalletOperationException("operation_conflict", "Компенсация уже привязана к другой операции.");
        }

        // All credit writers acquire the same transaction lock before their writes.
        // The lock also protects a destination that does not exist yet.
        await using (var check = new NpgsqlCommand("""
            SELECT o.amount, o.status, a.currency FROM wallet_operations o
            JOIN wallet_accounts a ON a.id = o.account_id
            WHERE o.account_id = @id AND o.operation_id = @operation
            """, connection, transaction))
        {
            check.Parameters.AddWithValue("id", recipientId);
            check.Parameters.AddWithValue("operation", operationId);
            await using var reader = await check.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                if (debit.Status != WalletOperationStatus.Debited || reader.GetDecimal(0) != amount
                    || reader.GetString(1) != nameof(WalletOperationStatus.Credited)
                    || !string.Equals(reader.GetString(2), currency, StringComparison.OrdinalIgnoreCase))
                    throw new WalletOperationException("operation_conflict", "Обнаружена несовместимая операция получателя.");

                // A credit may have won the race before compensation acquired the lock.
                return new WalletOperation(operationId, amount, WalletOperationStatus.Credited);
            }
        }

        var refund = sender.RefundDebit(operationId, amount, currency);
        if (refund != debit)
            await SaveAsync(connection, transaction, sender, refund, cancellationToken);

        await using (var cancel = new NpgsqlCommand("""
            INSERT INTO wallet_cancelled_credits (account_id, operation_id, sender_account_id)
            VALUES (@id, @operation, @sender) ON CONFLICT (account_id, operation_id) DO NOTHING
            """, connection, transaction))
        {
            cancel.Parameters.AddWithValue("id", recipientId);
            cancel.Parameters.AddWithValue("operation", operationId);
            cancel.Parameters.AddWithValue("sender", senderId);
            if (await cancel.ExecuteNonQueryAsync(cancellationToken) == 0 && debit.Status != WalletOperationStatus.Refunded)
                throw new WalletOperationException("operation_conflict", "Зачисление уже связано с другой компенсацией.");
        }

        await transaction.CommitAsync(cancellationToken);
        return refund;
    }

    private static async Task LockCreditAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid accountId, Guid operationId, CancellationToken cancellationToken)
    {
        // Hash collisions can only serialize unrelated credits; they cannot change the fenced key.
        await using var command = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", connection, transaction);
        command.Parameters.AddWithValue("key", $"wallet-credit:{accountId:D}:{operationId:D}");
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<WalletOperation> ApplyAsync(Guid accountId, Guid operationId,
        Func<WalletAccount, WalletOperation> apply, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var account = await LoadForUpdateAsync(connection, transaction, accountId, cancellationToken);
        var previous = account.FindOperation(operationId);
        var operation = apply(account);

        if (operation != previous)
        {
            await SaveAsync(connection, transaction, account, operation, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return operation;
    }

    private static async Task<WalletAccount> LoadForUpdateAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid accountId, CancellationToken cancellationToken)
    {
        string currency;
        decimal balance;
        decimal reservedBalance;
        // Lock the account first. All writers take this same lock before reading operations.
        await using (var command = new NpgsqlCommand("""
            SELECT currency, balance, reserved_balance FROM wallet_accounts WHERE id = @id FOR UPDATE
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", accountId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new KeyNotFoundException("Счёт не найден.");

            currency = reader.GetString(0);
            balance = reader.GetDecimal(1);
            reservedBalance = reader.GetDecimal(2);
        }

        var operations = new List<WalletOperation>();
        await using (var command = new NpgsqlCommand("""
            SELECT operation_id, amount, status FROM wallet_operations WHERE account_id = @id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", accountId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                operations.Add(new WalletOperation(reader.GetGuid(0), reader.GetDecimal(1),
                    Enum.Parse<WalletOperationStatus>(reader.GetString(2))));
        }

        try
        {
            return WalletAccount.Restore(accountId, currency, balance, reservedBalance, operations);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException("Stored wallet account is inconsistent.", ex);
        }
    }

    private static async Task SaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        WalletAccount account, WalletOperation operation, CancellationToken cancellationToken)
    {
        await using (var command = new NpgsqlCommand("""
            UPDATE wallet_accounts
            SET balance = @balance, reserved_balance = @reserved
            WHERE id = @id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", account.Id);
            command.Parameters.AddWithValue("balance", account.Balance);
            command.Parameters.AddWithValue("reserved", account.ReservedBalance);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var command = new NpgsqlCommand("""
            INSERT INTO wallet_operations (account_id, operation_id, amount, status)
            VALUES (@id, @operation, @amount, @status)
            ON CONFLICT (account_id, operation_id) DO UPDATE SET status = EXCLUDED.status
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", account.Id);
            command.Parameters.AddWithValue("operation", operation.OperationId);
            command.Parameters.AddWithValue("amount", operation.Amount);
            command.Parameters.AddWithValue("status", operation.Status.ToString());
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
