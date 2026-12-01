using Microsoft.Extensions.Caching.Distributed;

namespace SARE.Api.Services;

// Distributed registration gate for new carts (in-memory locally or shared via Redis across instances).
// Closed by default until an admin explicitly opens it.
public sealed class CartRegistrationGate(IDistributedCache cache)
{
    private const string CacheKey = "sare:cart:registration-open";

    public async Task<bool> IsOpenAsync(CancellationToken ct = default)
    {
        var value = await cache.GetStringAsync(CacheKey, ct);
        return string.Equals(value, "1", StringComparison.Ordinal);
    }

    public async Task<bool> SetAsync(bool open, CancellationToken ct = default)
    {
        if (open)
            await cache.SetStringAsync(CacheKey, "1", ct);
        else
            await cache.RemoveAsync(CacheKey, ct);
        return open;
    }
}

