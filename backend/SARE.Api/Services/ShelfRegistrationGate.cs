using Microsoft.Extensions.Caching.Distributed;

namespace SARE.Api.Services;

// Distributed registration gate for new shelves (in-memory locally or shared via Redis across instances).
// Closed by default until an admin explicitly opens it, and auto-closes after DefaultOpenDuration
// so an abandoned onboarding window never stays anonymously open indefinitely.
public sealed class ShelfRegistrationGate(IDistributedCache cache)
{
    private const string CacheKey = "sare:shelf:registration-open";
    public static readonly TimeSpan DefaultOpenDuration = TimeSpan.FromMinutes(15);

    public async Task<bool> IsOpenAsync(CancellationToken ct = default)
    {
        var value = await cache.GetStringAsync(CacheKey, ct);
        return string.Equals(value, "1", StringComparison.Ordinal);
    }

    public async Task<bool> SetAsync(bool open, CancellationToken ct = default, TimeSpan? openDuration = null)
    {
        if (open)
        {
            var duration = openDuration ?? DefaultOpenDuration;
            if (duration <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(openDuration), "Registration gate duration must be positive.");

            await cache.SetStringAsync(
                CacheKey,
                "1",
                new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = duration },
                ct);
        }
        else
        {
            await cache.RemoveAsync(CacheKey, ct);
        }
        return open;
    }
}
