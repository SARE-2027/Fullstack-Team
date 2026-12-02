namespace SARE.Api.Services;

/// <summary>
/// Atomically tracks active SignalR connection IDs joined to each cart so token rotation can
/// immediately evict revoked devices from cart and session broadcast groups without TOCTOU races.
/// </summary>
public sealed class CartConnectionRegistry
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, HashSet<string>> _cartConnections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _connectionCart = new(StringComparer.Ordinal);

    public void Track(string cartId, string connectionId)
    {
        lock (_lock)
        {
            if (_connectionCart.TryGetValue(connectionId, out var previousCartId) && previousCartId != cartId)
                RemoveFromCartLocked(previousCartId, connectionId);

            _connectionCart[connectionId] = cartId;
            if (!_cartConnections.TryGetValue(cartId, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                _cartConnections[cartId] = set;
            }
            set.Add(connectionId);
        }
    }

    public void Untrack(string connectionId)
    {
        lock (_lock)
        {
            if (_connectionCart.Remove(connectionId, out var cartId))
                RemoveFromCartLocked(cartId, connectionId);
        }
    }

    public void Untrack(string cartId, string connectionId)
    {
        lock (_lock)
        {
            if (_connectionCart.TryGetValue(connectionId, out var current) && current == cartId)
                _connectionCart.Remove(connectionId);

            RemoveFromCartLocked(cartId, connectionId);
        }
    }

    public IReadOnlyList<string> DrainCart(string cartId)
    {
        lock (_lock)
        {
            if (!_cartConnections.Remove(cartId, out var set))
                return [];

            var connectionIds = set.ToList();
            foreach (var connectionId in connectionIds)
            {
                if (_connectionCart.TryGetValue(connectionId, out var current) && current == cartId)
                    _connectionCart.Remove(connectionId);
            }
            return connectionIds;
        }
    }

    private void RemoveFromCartLocked(string cartId, string connectionId)
    {
        if (_cartConnections.TryGetValue(cartId, out var set))
        {
            set.Remove(connectionId);
            if (set.Count == 0)
                _cartConnections.Remove(cartId);
        }
    }
}
