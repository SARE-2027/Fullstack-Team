using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SARE.Api.Authorization;
using SARE.Application.Common.DTOs;
using SARE.Application.Common.Interfaces;
using SARE.Application.DTOs.Shelves;

namespace SARE.Api.Controllers.Shelves;

[ApiController]
[Route("api/v1/shelves")]
public sealed class ShelvesController(IShelfService service) : ControllerBase
{
    [HttpPost]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<ShelfRegistrationResponse>> Create(
        [FromBody] CreateShelfRequest request, CancellationToken ct) =>
        StatusCode(StatusCodes.Status201Created, await service.RegisterShelfAsync(request, ct));

    [HttpPost("{shelfId}/rotate-token")]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<ShelfTokenRotationResponse>> RotateToken(
        string shelfId, CancellationToken ct) =>
        Ok(await service.RotateShelfTokenAsync(shelfId, ct));

    [HttpGet]
    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public async Task<ActionResult<PagedResponse<ShelfSummaryResponse>>> List(
        [FromQuery] ShelfQuery query, CancellationToken ct) =>
        Ok(await service.GetShelvesAsync(query, ct));

    [HttpGet("{shelfId}")]
    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public async Task<ActionResult<ShelfSummaryResponse>> Get(string shelfId, CancellationToken ct) =>
        Ok(await service.GetShelfSummaryAsync(shelfId, ct));

    [HttpPut("{shelfId}/variant")]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    public async Task<ActionResult<ShelfSummaryResponse>> AssignVariant(
        string shelfId, [FromBody] AssignShelfVariantRequest request, CancellationToken ct) =>
        Ok(await service.AssignVariantAsync(shelfId, request, ct));

    [HttpPatch("{shelfId}/status")]
    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public async Task<ActionResult<ShelfSummaryResponse>> UpdateStatus(
        string shelfId, [FromBody] UpdateShelfStatusRequest request, CancellationToken ct) =>
        Ok(await service.UpdateStatusAsync(shelfId, request, ct));

    [HttpPost("{shelfId}/reconcile")]
    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public async Task<ActionResult<ShelfSummaryResponse>> Reconcile(
        string shelfId, [FromQuery] bool includeOverduePickups = false, CancellationToken ct = default) =>
        Ok(await service.ReconcileShelfAsync(shelfId, includeOverduePickups, ct));

    [HttpPost("{shelfId}/movements/{movementId:guid}/resolve")]
    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public async Task<ActionResult<ShelfSummaryResponse>> ResolveMovement(
        string shelfId, Guid movementId, CancellationToken ct) =>
        Ok(await service.ResolveMovementAsync(shelfId, movementId, ct));

    [HttpGet("{shelfId}/movements")]
    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public async Task<ActionResult<IReadOnlyList<ShelfMovementResponse>>> Movements(
        string shelfId, [FromQuery] bool pendingOnly = false, [FromQuery] bool overdueOnly = false,
        [FromQuery] int limit = 100, CancellationToken ct = default) =>
        Ok(await service.GetShelfMovementsAsync(shelfId, pendingOnly, overdueOnly, limit, ct));

    // Hardware telemetry authenticated via X-Shelf-Token and protected by rate limiting.
    [HttpPatch("{shelfId}/telemetry")]
    [AllowAnonymous]
    [EnableRateLimiting("ShelfHardwareTelemetry")]
    public async Task<ActionResult<ShelfTelemetryResponse>> UpdateTelemetry(
        string shelfId, [FromBody] UpdateShelfTelemetryRequest request,
        [FromHeader(Name = "X-Shelf-Token")] string? shelfToken, CancellationToken ct) =>
        Ok(await service.UpdateTelemetryAsync(shelfId, request, shelfToken, ct));
}
