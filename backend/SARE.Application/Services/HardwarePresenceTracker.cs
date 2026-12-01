using SARE.Application.Common.Interfaces;

namespace SARE.Application.Services;

public sealed class HardwarePresenceTracker : IHardwarePresenceTracker
{
    private readonly Lock _gate = new();
    private readonly Dictionary<HardwareDeviceKind, HashSet<string>> _onlineByKind = new()
    {
        [HardwareDeviceKind.Cart] = new(StringComparer.Ordinal),
        [HardwareDeviceKind.Shelf] = new(StringComparer.Ordinal)
    };

    public void MarkOnline(HardwareDeviceKind kind, string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;
        lock (_gate)
        {
            _onlineByKind[kind].Add(deviceId);
        }
    }

    public IReadOnlyList<T> DetectOfflineTransitions<T>(
        HardwareDeviceKind kind,
        IReadOnlyList<T> currentDevices,
        Func<T, string> getId,
        Func<T, bool> isOnline)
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
                    tracked.Add(id);
                }
                else if (tracked.Remove(id))
                {
                    newlyOffline.Add(device);
                }
            }

            // Prune IDs of any removed devices so memory stays bounded.
            tracked.IntersectWith(existingIds);
            return newlyOffline;
        }
    }
}
