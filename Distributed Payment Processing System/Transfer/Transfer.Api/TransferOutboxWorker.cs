using Transfer.Infrastructure.Messaging;

namespace Transfer.Api;

internal sealed class TransferOutboxWorker(
    IServiceScopeFactory scopes,
    TransferKafkaOptions options,
    ILogger<TransferOutboxWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var relay = scope.ServiceProvider.GetRequiredService<TransferOutboxRelay>();
                var count = await relay.PublishBatchAsync(options.BatchSize, stoppingToken);
                if (count < options.BatchSize)
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Outbox publication failed; pending events will be retried.");
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
    }
}
