namespace SARE.Application.Common.Interfaces;

public enum HardwareDeviceKind
{
    Cart,
    Shelf
}

public interface IHardwarePresenceTracker
{
    void MarkOnline(HardwareDeviceKind kind, string deviceId);

    IReadOnlyList<T> DetectOfflineTransitions<T>(
        HardwareDeviceKind kind,
        IReadOnlyList<T> currentDevices,
        Func<T, string> getId,
        Func<T, bool> isOnline,
        DateTime? sweepStartedAtUtc = null);
}
