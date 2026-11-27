using SARE.Application.DTOs.Shelves;

namespace SARE.Application.Common.Interfaces;

public interface IShelfService
{
    Task<ShelfRegistrationResponse> RegisterShelfAsync(CreateShelfRequest request, CancellationToken ct = default);
    Task<IReadOnlyList<ShelfSummaryResponse>> GetAllShelvesAsync(CancellationToken ct = default);
    Task<ShelfSummaryResponse> GetShelfSummaryAsync(string shelfId, CancellationToken ct = default);
    Task<ShelfSummaryResponse> AssignVariantAsync(string shelfId, AssignShelfVariantRequest request, CancellationToken ct = default);
    Task<ShelfSummaryResponse> UpdateStatusAsync(string shelfId, UpdateShelfStatusRequest request, CancellationToken ct = default);
    Task<ShelfSummaryResponse> ReconcileShelfAsync(string shelfId, CancellationToken ct = default);
    Task<IReadOnlyList<ShelfMovementResponse>> GetShelfMovementsAsync(
        string shelfId, bool pendingOnly = false, bool overdueOnly = false, int limit = 100, CancellationToken ct = default);
    Task<ShelfTelemetryResponse> UpdateTelemetryAsync(
        string shelfId, UpdateShelfTelemetryRequest request, string? hardwareToken = null, CancellationToken ct = default);
    Task<ShelfMovementResult> ReportMovementAsync(string shelfId, ReportShelfMovementRequest request, CancellationToken ct = default);
    Task<ShelfDashboardSummaryResponse> GetDashboardSummaryAsync(CancellationToken ct = default);
}
