using SARE.Application.DTOs.Cart;

namespace SARE.Application.Common.Interfaces;

public interface ICartPresenceTracker
{
    void MarkOnline(string cartId);
    IReadOnlyList<CartFleetItemResponse> DetectOfflineTransitions(IReadOnlyList<CartFleetItemResponse> currentCarts);
}
