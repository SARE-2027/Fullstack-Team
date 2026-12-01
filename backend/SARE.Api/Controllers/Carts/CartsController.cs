using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SARE.Api.Authorization;
using SARE.Application.Common.Interfaces;
using SARE.Application.DTOs.Cart;

namespace SARE.Api.Controllers.Carts;

[ApiController]
[Route("api/v1/carts")]
public sealed class CartsController(
    ICartService service,
    ISessionService sessionService) : ControllerBase
{
    [HttpPost]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<CartRegistrationResponse>> Create(
        [FromBody] CreateCartRequest request, CancellationToken ct)
    {
        var cart = await service.RegisterCartAsync(request, ct);
        return StatusCode(StatusCodes.Status201Created, cart);
    }

    [HttpPost("{cartId}/rotate-token")]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<CartTokenRotationResponse>> RotateToken(
        string cartId, CancellationToken ct) =>
        Ok(await service.RotateCartTokenAsync(cartId, ct));

    [HttpGet]
    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public async Task<ActionResult<IReadOnlyList<CartFleetItemResponse>>> List(CancellationToken ct) =>
        Ok(await service.GetCartsAsync(ct));

    [HttpGet("{cartId}")]
    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public async Task<ActionResult<CartFleetItemResponse>> Get(string cartId, CancellationToken ct) =>
        Ok(await service.GetCartSummaryAsync(cartId, ct));

    [HttpPatch("{cartId}/status")]
    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public async Task<ActionResult<CartFleetItemResponse>> UpdateStatus(
        string cartId, [FromBody] UpdateCartStatusRequest request, CancellationToken ct) =>
        Ok(await service.UpdateCartStatusAsync(cartId, request, ct));

    [HttpGet("{cartId}/session")]
    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public async Task<ActionResult<CartSummaryResponse>> GetActiveSession(
        string cartId, CancellationToken ct) =>
        Ok(await sessionService.GetActiveSessionByCartIdAsync(cartId, ct));

    // Hardware telemetry authenticated via X-Cart-Token and protected by rate limiting.
    [HttpPatch("{cartId}/telemetry")]
    [AllowAnonymous]
    [EnableRateLimiting("CartHardwareTelemetry")]
    public async Task<ActionResult<CartTelemetryResponse>> UpdateTelemetry(
        string cartId,
        [FromBody] UpdateCartTelemetryRequest request,
        [FromHeader(Name = "X-Cart-Token")] string? cartToken,
        CancellationToken ct) =>
        Ok(await service.UpdateCartTelemetryAsync(cartId, request, cartToken, ct));
}
