using Microsoft.Extensions.Caching.Distributed;

namespace SARE.Api.Services;

// مفتاح تسجيل الرفوف الجديدة عبر IDistributedCache (يعمل محليًا في الـRAM أو مشتركًا عند ربط Redis)،
// مشترك بين كل اتصالات ShelfHub ومقفول افتراضيًا حتى يفتحه الأدمن.
public sealed class ShelfRegistrationGate(IDistributedCache cache)
{
    private const string CacheKey = "sare:shelf:registration-open";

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
