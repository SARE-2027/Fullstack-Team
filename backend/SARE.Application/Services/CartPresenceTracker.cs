using SARE.Application.Common.Interfaces;
using SARE.Application.DTOs.Cart;

namespace SARE.Application.Services;

public sealed class CartPresenceTracker : ICartPresenceTracker
{
    private readonly Lock _gate = new();
    private readonly HashSet<string> _onlineCartIds = new(StringComparer.Ordinal);

    public void MarkOnline(string cartId)
    {
        if (string.IsNullOrWhiteSpace(cartId)) return;
        lock (_gate)
        {
            _onlineCartIds.Add(cartId);
        }
    }

    public IReadOnlyList<CartFleetItemResponse> DetectOfflineTransitions(IReadOnlyList<CartFleetItemResponse> currentCarts)
    {
        lock (_gate)
        {
            var existingIds = new HashSet<string>(currentCarts.Count, StringComparer.Ordinal);
            var newlyOffline = new List<CartFleetItemResponse>();

            foreach (var cart in currentCarts)
            {
                existingIds.Add(cart.CartId);
                if (cart.IsOnline)
                {
                    _onlineCartIds.Add(cart.CartId);
                }
                else if (_onlineCartIds.Remove(cart.CartId))
                {
                    newlyOffline.Add(cart);
                }
            }

            // Prune IDs of any deleted carts so memory stays bounded.
            _onlineCartIds.IntersectWith(existingIds);
            return newlyOffline;
        }
    }
}
