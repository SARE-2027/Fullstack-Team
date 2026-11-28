using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SARE.Api.Authorization;
using SARE.Application.Common.Interfaces;
using SARE.Application.DTOs.Cart;

namespace SARE.Api.Controllers.Admin;

[ApiController]
[Route("api/v1/admin/sessions")]
[Authorize(Policy = AuthorizationPolicies.Admin)]
public class AdminSessionsController(
    ISessionService sessionService,
    ICartService cartService,
    ICartMovementService movements) : ControllerBase
{
    // GET /api/v1/admin/sessions: initial state and reconnect synchronization for admins.
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<CartSummaryResponse>>> GetSessions(CancellationToken ct)
    {
        return Ok(await sessionService.GetSessionsAsync(ct));
    }

    // POST /api/v1/admin/sessions
    [HttpPost]
    public async Task<IActionResult> StartSession(
        [FromBody] StartSessionRequest request,
        CancellationToken ct)
    {
        var result = await sessionService.StartSessionAsync(request, ct);
        return Created($"/api/v1/admin/sessions/{result.SessionId}", result);
    }

    // GET /api/v1/admin/sessions/{id}
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetSessionSummary(Guid id, CancellationToken ct)
    {
        var result = await sessionService.GetSessionSummaryAsync(id, ct);
        return Ok(result);
    }

    // POST /api/v1/admin/sessions/{id}/close
    [HttpPost("{id:guid}/close")]
    public async Task<IActionResult> CloseSession(
        Guid id,
        [FromBody] CloseSessionRequest? request,
        CancellationToken ct)
    {
        var result = await sessionService.CloseSessionAsync(id, request, ct);
        return Ok(result);
    }

    // POST /api/v1/admin/sessions/{sessionId}/checkout
    [HttpPost("{sessionId:guid}/checkout")]
    public async Task<ActionResult<CheckoutResponseDto>> Checkout(
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        var response = await cartService.CheckoutSessionAsync(sessionId, cancellationToken);
        return Ok(response);
    }

    // HTTP and SignalR share one movement service and one result contract.
    [HttpPost("{sessionId:guid}/movements")]
    public async Task<ActionResult<CartMovementResult>> ReportMovement(
        Guid sessionId,
        [FromBody] CartMovementRequest request,
        CancellationToken ct)
    {
        return Ok(await movements.ReportAsync(sessionId, request, ct));
    }

    [HttpPost("{sessionId:guid}/exit-confirmation")]
    public async Task<ActionResult<CartMovementResult>> ConfirmExit(
        Guid sessionId,
        [FromBody] ConfirmExitChoiceRequest request,
        CancellationToken ct)
    {
        return Ok(await movements.ConfirmExitAsync(sessionId, request, ct));
    }
}
