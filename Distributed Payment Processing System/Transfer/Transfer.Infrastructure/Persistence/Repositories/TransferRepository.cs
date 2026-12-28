using Transfer.Domain.Transfers;
using Microsoft.EntityFrameworkCore;
using Transfer.Infrastructure.Common;
using Transfer.Application.Abstractions.Persistence;
using Npgsql;
using Transfer.Infrastructure.Persistence.Outbox;
namespace Transfer.Infrastructure.Persistence.Repositories;

public class TransferRepository : ITransferRepository
{
    private readonly TransferDbContext _dbContext;
    private readonly TimeProvider _timeProvider;
    public TransferRepository(TransferDbContext dbContext,TimeProvider timeProvider)
    {
        _dbContext = dbContext;
        _timeProvider = timeProvider;
    }

    public async Task<CreateOrGetTransferResult> CreateOrGetAsync(Domain.Transfers.Transfer transfer, CancellationToken cancellationToken = default)
    {
        var message = TransferOutboxMessage.FromTransfer(transfer);
        try
        {
            _dbContext.Transfers.Add(transfer);
            _dbContext.Outbox.Add(message);
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
            when (ex.InnerException is PostgresException pg &&
            pg.SqlState == PostgresErrorCodes.UniqueViolation &&
            pg.ConstraintName == "UX_Transfers_Sender_IdempotencyKey")
        {
            _dbContext.Entry(transfer).State = EntityState.Detached;
            _dbContext.Entry(message).State = EntityState.Detached;

            var existing = await GetByIdempotencyKeyAsync(
                transfer.SenderAccountId,
                transfer.IdempotencyKey,
                cancellationToken);
            
            if(existing == null) throw new InfrastructureException("Конфликт идемпотентности, но перевод не найден", ex);

            return new CreateOrGetTransferResult(existing,false);
        } 

        
        
        return new CreateOrGetTransferResult(transfer, true);
    }

    public async Task<bool> AnyAsync(TransferId transferId, CancellationToken cancellationToken = default)
    {
        bool any = await _dbContext.Transfers.AnyAsync(t => t.Id == transferId, cancellationToken);
        return any;
    }

    public async Task<Domain.Transfers.Transfer?> GetByIdAsync(TransferId transferId, CancellationToken cancellationToken = default)
    {
        Domain.Transfers.Transfer? transfer = await _dbContext.Transfers.FindAsync(new object[] {transferId},cancellationToken);
        return transfer;
    }

    public async Task<Domain.Transfers.Transfer?> GetByIdempotencyKeyAsync(AccountId senderAccountId, IdempotencyKey idempotencyKey, CancellationToken cancellationToken = default)
    {
        Domain.Transfers.Transfer? transfer = await _dbContext.Transfers.FirstOrDefaultAsync(t =>
        t.SenderAccountId == senderAccountId &&
        t.IdempotencyKey == idempotencyKey,cancellationToken);
        return transfer;
    }

    public async Task UpdateAsync(Domain.Transfers.Transfer transfer, CancellationToken cancellationToken = default)
    {
        var entry = _dbContext.Entry(transfer);
        if (entry.State == EntityState.Detached)
            throw new InfrastructureException("Перевод должен быть загружен в текущем контексте.");

        var statusChanged = entry.Property(t => t.Status).OriginalValue != transfer.Status;
        transfer.UpdateVersion(_timeProvider.GetUtcNow());

        try
        {
            if (!statusChanged)
            {
                await _dbContext.SaveChangesAsync(cancellationToken);
                return;
            }

            // Check the optimistic version before writing the event. Both saves
            // participate in the same transaction, including rollback on failure.
            await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
            await _dbContext.SaveChangesAsync(cancellationToken);
            _dbContext.Outbox.Add(TransferOutboxMessage.FromTransfer(transfer));
            await _dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException exception)
        {
            throw new InfrastructureException("Перевод уже изменен другим процессом", exception);
        }
    }
}
