namespace SARE.Api.Services;

/// <summary>
/// Atomically tracks active SignalR connection IDs joined to each shelf so token rotation can
/// immediately evict revoked devices from shelf broadcast groups without TOCTOU races.
/// </summary>
public sealed class ShelfConnectionRegistry
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, HashSet<string>> _shelfConnections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _connectionShelf = new(StringComparer.Ordinal);

    public void Track(string shelfId, string connectionId)
    {
        lock (_lock)
        {
            if (_connectionShelf.TryGetValue(connectionId, out var previousShelfId) && previousShelfId != shelfId)
                RemoveFromShelfLocked(previousShelfId, connectionId);

            _connectionShelf[connectionId] = shelfId;
            if (!_shelfConnections.TryGetValue(shelfId, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                _shelfConnections[shelfId] = set;
            }
            set.Add(connectionId);
        }
    }

    public void Untrack(string connectionId)
    {
        lock (_lock)
        {
            if (_connectionShelf.Remove(connectionId, out var shelfId))
                RemoveFromShelfLocked(shelfId, connectionId);
        }
    }

    public void Untrack(string shelfId, string connectionId)
    {
        lock (_lock)
        {
            if (_connectionShelf.TryGetValue(connectionId, out var current) && current == shelfId)
                _connectionShelf.Remove(connectionId);

            RemoveFromShelfLocked(shelfId, connectionId);
        }
    }

    public IReadOnlyList<string> DrainShelf(string shelfId)
    {
        lock (_lock)
        {
            if (!_shelfConnections.Remove(shelfId, out var set))
                return [];

            var connectionIds = set.ToList();
            foreach (var connectionId in connectionIds)
            {
                if (_connectionShelf.TryGetValue(connectionId, out var current) && current == shelfId)
                    _connectionShelf.Remove(connectionId);
            }
            return connectionIds;
        }
    }

    private void RemoveFromShelfLocked(string shelfId, string connectionId)
    {
        if (_shelfConnections.TryGetValue(shelfId, out var set))
        {
            set.Remove(connectionId);
            if (set.Count == 0)
                _shelfConnections.Remove(shelfId);
        }
    }
}
