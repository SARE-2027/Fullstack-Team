using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SARE.Api.Authorization;
using SARE.Application.Common.DTOs;
using SARE.Application.Common.Exceptions;
using SARE.Application.Common.Interfaces;
using SARE.Application.DTOs.Cart;

namespace SARE.Api.Controllers.Carts;

[ApiController]
[Route("api/v1/sessions")]
public sealed class SessionsController(
    ISessionService sessionService,
    ICartService cartService,
    ICartMovementService movements,
    ICurrentUserService currentUser) : ControllerBase
{
    [HttpGet]
    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public async Task<ActionResult<PagedResponse<CartSummaryResponse>>> GetSessions(
        [FromQuery] SessionQuery query,
        CancellationToken ct) =>
        Ok(await sessionService.GetSessionsAsync(query, ct));

    [HttpPost]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    public async Task<IActionResult> StartSession(
        [FromBody] StartSessionRequest request,
        CancellationToken ct)
    {
        var result = await sessionService.StartSessionAsync(request, ct);
        return Created($"/api/v1/sessions/{result.SessionId}", result);
    }

    [HttpGet("{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public async Task<IActionResult> GetSessionSummary(Guid id, CancellationToken ct) =>
        Ok(await sessionService.GetSessionSummaryAsync(id, ct));

    [HttpPost("{id:guid}/close")]
    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public async Task<IActionResult> CloseSession(
        Guid id,
        [FromBody] CloseSessionRequest? request,
        CancellationToken ct)
    {
        if (currentUser.UserId is not { } actorUserId || actorUserId == Guid.Empty)
            throw new UnauthorizedException("An identifiable user is required to close a session.");

        // Always bind ClosedByUserId from the authenticated JWT rather than trusting the request body.
        var effectiveRequest = (request ?? new CloseSessionRequest()) with { ClosedByUserId = actorUserId };
        return Ok(await sessionService.CloseSessionAsync(id, effectiveRequest, ct));
    }

    [HttpPost("{sessionId:guid}/checkout")]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    public async Task<ActionResult<CheckoutResponseDto>> Checkout(
        Guid sessionId,
        CancellationToken cancellationToken) =>
        Ok(await cartService.CheckoutSessionAsync(sessionId, cancellationToken));

    [HttpPost("{sessionId:guid}/movements")]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    public async Task<ActionResult<CartMovementResult>> ReportMovement(
        Guid sessionId,
        [FromBody] CartMovementRequest request,
        CancellationToken ct) =>
        Ok(await movements.ReportAsync(sessionId, request, ct));

    [HttpPost("{sessionId:guid}/exit-confirmation")]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    public async Task<ActionResult<CartMovementResult>> ConfirmExit(
        Guid sessionId,
        [FromBody] ConfirmExitChoiceRequest request,
        CancellationToken ct) =>
        Ok(await movements.ConfirmExitAsync(sessionId, request, ct));

    [HttpPost("{sessionId:guid}/staff-request")]
    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public async Task<ActionResult<CartMovementResult>> RequestStaff(
        Guid sessionId, CartAuditCommand request, CancellationToken ct) =>
        Ok(await movements.RequestStaffAsync(sessionId, request, ct));

    [HttpPost("{sessionId:guid}/audit/start")]
    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public async Task<ActionResult<CartMovementResult>> StartAudit(
        Guid sessionId, CartAuditCommand request, CancellationToken ct) =>
        Ok(await movements.ManageAuditAsync(sessionId, CartAuditAction.Start,
            currentUser.UserId.GetValueOrDefault(), request, ct));

    [HttpPost("{sessionId:guid}/audit/remove-item")]
    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public async Task<ActionResult<CartMovementResult>> RemoveAuditItem(
        Guid sessionId, CartAuditCommand request, CancellationToken ct) =>
        Ok(await movements.ManageAuditAsync(sessionId, CartAuditAction.RemoveItem,
            currentUser.UserId.GetValueOrDefault(), request, ct));

    [HttpPost("{sessionId:guid}/audit/commit")]
    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public async Task<ActionResult<CartMovementResult>> CommitAudit(
        Guid sessionId, CartAuditCommand request, CancellationToken ct) =>
        Ok(await movements.ManageAuditAsync(sessionId, CartAuditAction.Commit,
            currentUser.UserId.GetValueOrDefault(), request, ct));
}
