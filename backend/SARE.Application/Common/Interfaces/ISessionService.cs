using SARE.Application.Common.DTOs;
using SARE.Application.DTOs.Cart;

namespace SARE.Application.Common.Interfaces;

public interface ISessionService
{
    Task<PagedResponse<CartSummaryResponse>> GetSessionsAsync(
        SessionQuery? query = null,
        CancellationToken ct = default);

    Task<CartSummaryResponse> StartSessionAsync(
        StartSessionRequest request,
        CancellationToken ct = default);

    Task<CartSummaryResponse> GetSessionSummaryAsync(
        Guid sessionId,
        CancellationToken ct = default);

    Task<CartSummaryResponse> GetActiveSessionByCartIdAsync(
        string cartId,
        CancellationToken ct = default);

    Task<CartSummaryResponse> CloseSessionAsync(
        Guid sessionId,
        CloseSessionRequest? request = null,
        CancellationToken ct = default);
}
