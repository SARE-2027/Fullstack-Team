using Microsoft.Extensions.Options;
using SARE.Application.Common;
using SARE.Application.Common.Interfaces;

namespace SARE.Api.Services;

public sealed class ShelfMaintenanceBackgroundService(
    IServiceScopeFactory scopeFactory,
    IOptions<ShelfOptions> options,
    ILogger<ShelfMaintenanceBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, options.Value.MaintenanceIntervalSeconds)));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var shelfService = scope.ServiceProvider.GetRequiredService<IShelfService>();
                var expired = await shelfService.ExpireOverduePickupsAsync(stoppingToken);
                if (expired > 0)
                    logger.LogInformation("Expired {ExpiredCount} overdue pending shelf pickups.", expired);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unhandled error expiring overdue shelf pickups.");
            }
        }
    }
}
