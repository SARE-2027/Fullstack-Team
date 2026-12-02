using SARE.Application.Common.Interfaces;

namespace SARE.Application.Services;

public sealed class HardwarePresenceTracker(TimeProvider? timeProvider = null) : IHardwarePresenceTracker
{
    private readonly Lock _gate = new();
    private readonly Dictionary<HardwareDeviceKind, Dictionary<string, DateTime>> _onlineByKind = new()
    {
        [HardwareDeviceKind.Cart] = new(StringComparer.Ordinal),
        [HardwareDeviceKind.Shelf] = new(StringComparer.Ordinal)
    };

    private DateTime UtcNow() => (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    public void MarkOnline(HardwareDeviceKind kind, string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;
        var now = UtcNow();
        lock (_gate)
        {
            var tracked = _onlineByKind[kind];
            if (!tracked.TryGetValue(deviceId, out var existing) || now > existing)
                tracked[deviceId] = now;
        }
    }

    public IReadOnlyList<T> DetectOfflineTransitions<T>(
        HardwareDeviceKind kind,
        IReadOnlyList<T> currentDevices,
        Func<T, string> getId,
        Func<T, bool> isOnline,
        DateTime? sweepStartedAtUtc = null)
    {
        lock (_gate)
        {
            var tracked = _onlineByKind[kind];
            var existingIds = new HashSet<string>(currentDevices.Count, StringComparer.Ordinal);
            var newlyOffline = new List<T>();

            foreach (var device in currentDevices)
            {
                var id = getId(device);
                existingIds.Add(id);

                if (isOnline(device))
                {
                    tracked.TryAdd(id, DateTime.MinValue);
                }
                else if (tracked.TryGetValue(id, out var lastMarkedOnlineUtc))
                {
                    // Ignore stale sweep snapshots when a live heartbeat marked this device online
                    // at or after the sweep began reading from the database.
                    if (sweepStartedAtUtc.HasValue && lastMarkedOnlineUtc >= sweepStartedAtUtc.Value)
                        continue;

                    tracked.Remove(id);
                    newlyOffline.Add(device);
                }
            }

            // Prune IDs of removed devices while preserving newly registered devices marked online mid-sweep.
            List<string>? toPrune = null;
            foreach (var (id, lastMarkedOnlineUtc) in tracked)
            {
                if (existingIds.Contains(id)) continue;
                if (sweepStartedAtUtc.HasValue && lastMarkedOnlineUtc >= sweepStartedAtUtc.Value) continue;
                (toPrune ??= []).Add(id);
            }
            if (toPrune is not null)
            {
                foreach (var id in toPrune)
                    tracked.Remove(id);
            }

            return newlyOffline;
        }
    }
}
