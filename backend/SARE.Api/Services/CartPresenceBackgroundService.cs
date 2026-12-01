using SARE.Application.Common;
using SARE.Application.Common.Interfaces;

namespace SARE.Api.Services;

public sealed class CartPresenceBackgroundService(
    IServiceScopeFactory scopeFactory,
    ICartPresenceTracker presenceTracker,
    ILogger<CartPresenceBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Seed currently online carts on startup without emitting false offline alerts.
        await SafeSweepAsync(stoppingToken);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(CartFleetRules.PresenceCheckIntervalSeconds));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await SafeSweepAsync(stoppingToken);
        }
    }

    public async Task<int> SweepOnceAsync(CancellationToken ct = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var cartService = scope.ServiceProvider.GetRequiredService<ICartService>();
        var notifications = scope.ServiceProvider.GetRequiredService<ICartNotificationService>();

        var carts = await cartService.GetCartsAsync(ct);
        var newlyOffline = presenceTracker.DetectOfflineTransitions(carts);
        if (newlyOffline.Count == 0) return 0;

        await Task.WhenAll(newlyOffline.Select(cart => notifications.NotifyCartUpdatedAsync(cart, ct)));
        logger.LogInformation("Broadcasted offline CartUpdated transition for {Count} cart(s).", newlyOffline.Count);
        return newlyOffline.Count;
    }

    private async Task SafeSweepAsync(CancellationToken stoppingToken)
    {
        try
        {
            await SweepOnceAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Graceful host shutdown.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled error while sweeping cart online/offline presence.");
        }
    }
}
