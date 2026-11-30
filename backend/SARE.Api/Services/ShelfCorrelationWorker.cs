using SARE.Application.Common.Interfaces;

namespace SARE.Api.Services;

public sealed class ShelfCorrelationWorker(
    IShelfCorrelationQueue queue,
    IServiceScopeFactory scopeFactory,
    ILogger<ShelfCorrelationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var workItem in queue.ReadAllAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var correlation = scope.ServiceProvider.GetRequiredService<IShelfCorrelationService>();
                await correlation.ProcessWorkItemAsync(workItem, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Unhandled error processing shelf correlation work item for cart movement {CartMovementId}.",
                    workItem.CartMovementId);
            }
        }
    }
}
