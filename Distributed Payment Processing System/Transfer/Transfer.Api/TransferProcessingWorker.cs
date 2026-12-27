using Microsoft.EntityFrameworkCore;
using Transfer.Application.Transfers.Processing;
using Transfer.Domain.Transfers;
using Transfer.Infrastructure.Persistence;

namespace Transfer.Api;

internal sealed class TransferProcessingWorker(
    IServiceScopeFactory scopes,
    ILogger<TransferProcessingWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        do
        {
            try
            {
                List<TransferId> pending;
                await using (var scope = scopes.CreateAsyncScope())
                {
                    var database = scope.ServiceProvider.GetRequiredService<TransferDbContext>();
                    pending = await database.Transfers.AsNoTracking()
                        .Where(t => t.Status == TransferStatus.Created || t.Status == TransferStatus.Processing
                            || t.Status == TransferStatus.FundsReserved || t.Status == TransferStatus.FundsDebited
                            || t.Status == TransferStatus.CompensationPending)
                        .OrderBy(t => t.UpdatedAt).Select(t => t.Id).ToListAsync(stoppingToken);
                }

                foreach (var id in pending)
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    try
                    {
                        await using var scope = scopes.CreateAsyncScope();
                        await scope.ServiceProvider.GetRequiredService<TransferProcessor>()
                            .AdvanceAsync(id, stoppingToken);
                    }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        // Never infer an unsuccessful payment from an HTTP/DB exception.
                        logger.LogWarning(ex, "Transfer {TransferId} remains pending; will retry.", id.Value);
                    }
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not scan pending transfers.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
