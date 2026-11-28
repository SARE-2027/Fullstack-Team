using Microsoft.AspNetCore.Mvc;
using SARE.Application.Common.Interfaces;
using SARE.Application.DTOs.Cart;

namespace SARE.Api.Controllers.Hardware;

[ApiController]
[Route("api/carts")]
public class CartTelemetryController(ISessionService sessionService) : ControllerBase
{
    // PATCH: /api/carts/{cartId} (device hardware telemetry authenticated via X-Cart-Token)
    [HttpPatch("{cartId}")]
    public async Task<IActionResult> UpdateCartTelemetry(
        string cartId,
        [FromBody] UpdateCartTelemetryRequest request,
        [FromHeader(Name = "X-Cart-Token")] string? cartToken,
        CancellationToken ct)
    {
        var result = await sessionService.UpdateCartTelemetryAsync(cartId, request, cartToken, ct);
        return Ok(result);
    }
}
