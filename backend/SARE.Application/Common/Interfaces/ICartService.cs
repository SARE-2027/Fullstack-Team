using SARE.Application.DTOs.Cart;

namespace SARE.Application.Common.Interfaces;

public interface ICartService
{
    Task<CartRegistrationResponse> RegisterCartAsync(CreateCartRequest request, CancellationToken cancellationToken = default);
    Task<CartTokenRotationResponse> RotateCartTokenAsync(string cartId, CancellationToken cancellationToken = default);
    Task<CartTelemetryResponse> UpdateCartTelemetryAsync(
        string cartId,
        UpdateCartTelemetryRequest request,
        string? hardwareToken = null,
        CancellationToken ct = default);
    Task<CartTelemetryResponse> UpdateAuthenticatedTelemetryAsync(
        string cartId,
        UpdateCartTelemetryRequest request,
        CancellationToken ct = default);
    Task<IReadOnlyList<CartFleetItemResponse>> GetCartsAsync(CancellationToken cancellationToken = default);
    Task<CartFleetItemResponse> GetCartSummaryAsync(string cartId, CancellationToken cancellationToken = default);
    Task<CartFleetItemResponse> UpdateCartStatusAsync(string cartId, UpdateCartStatusRequest request, CancellationToken cancellationToken = default);
    Task<CartDashboardSummaryResponse> GetDashboardSummaryAsync(CancellationToken cancellationToken = default);
    Task<CheckoutResponseDto> CheckoutSessionAsync(Guid sessionId, CancellationToken cancellationToken = default);
}
