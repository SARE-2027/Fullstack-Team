using SARE.Application.Common;
using SARE.Application.Common.Interfaces;
using SARE.Application.DTOs.Shelves;

namespace SARE.Api.Services;

public sealed class HardwarePresenceBackgroundService(
    IServiceScopeFactory scopeFactory,
    IHardwarePresenceTracker presenceTracker,
    ILogger<HardwarePresenceBackgroundService> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    private const int ShelfPageSize = 200;

    private DateTime UtcNow() => (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Seed currently online carts & shelves on startup without emitting false offline alerts.
        await SafeSweepAsync(stoppingToken);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(CartFleetRules.PresenceCheckIntervalSeconds));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await SafeSweepAsync(stoppingToken);
        }
    }

    public async Task<int> SweepOnceAsync(CancellationToken ct = default)
    {
        var total = 0;
        total += await SweepCartsAsync(ct);
        total += await SweepShelvesAsync(ct);
        return total;
    }

    private async Task<int> SweepCartsAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var cartService = scope.ServiceProvider.GetRequiredService<ICartService>();
            var notifications = scope.ServiceProvider.GetRequiredService<ICartNotificationService>();

            var sweepStartedAtUtc = UtcNow();
            var carts = await cartService.GetCartsAsync(ct);
            var newlyOffline = presenceTracker.DetectOfflineTransitions(
                HardwareDeviceKind.Cart, carts, c => c.CartId, c => c.IsOnline, sweepStartedAtUtc);
            if (newlyOffline.Count == 0) return 0;

            await Task.WhenAll(newlyOffline.Select(cart => notifications.NotifyCartUpdatedAsync(cart, ct)));
            logger.LogInformation("Broadcasted offline CartUpdated transition for {Count} cart(s).", newlyOffline.Count);
            return newlyOffline.Count;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled error while sweeping cart online/offline presence.");
            return 0;
        }
    }

    private async Task<int> SweepShelvesAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var shelfService = scope.ServiceProvider.GetRequiredService<IShelfService>();
            var notifications = scope.ServiceProvider.GetRequiredService<IShelfNotificationService>();

            var sweepStartedAtUtc = UtcNow();
            var allShelves = new List<ShelfSummaryResponse>();
            var page = 1;
            while (true)
            {
                var batch = await shelfService.GetShelvesAsync(new ShelfQuery(Page: page, PageSize: ShelfPageSize), ct);
                allShelves.AddRange(batch.Items);
                if (allShelves.Count >= batch.TotalCount || batch.Items.Count < ShelfPageSize)
                    break;
                page++;
            }

            var newlyOffline = presenceTracker.DetectOfflineTransitions(
                HardwareDeviceKind.Shelf, allShelves, s => s.ShelfId, s => s.IsOnline, sweepStartedAtUtc);
            if (newlyOffline.Count == 0) return 0;

            await Task.WhenAll(newlyOffline.Select(shelf => notifications.NotifyShelfUpdatedAsync(shelf, ct)));
            logger.LogInformation("Broadcasted offline ShelfUpdated transition for {Count} shelf(s).", newlyOffline.Count);
            return newlyOffline.Count;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled error while sweeping shelf online/offline presence.");
            return 0;
        }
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
    }
}
