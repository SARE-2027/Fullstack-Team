using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SARE.Application.Common.Exceptions;
using SARE.Application.Common.Interfaces;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Application.DTOs.Cart;
using SARE.Application.DTOs.Payments;
using SARE.Domain.Users;

namespace SARE.Api.Controllers;

[ApiController]
[Route("api/v1")]
public sealed class PaymentsController(
    IPaymentService paymentService,
    ISessionClaimService claimService,
    ISessionRepository sessions,
    ICurrentUserService currentUser) : ControllerBase
{
    [HttpPost("sessions/{sessionId:guid}/claim")]
    [Authorize]
    public async Task<ActionResult<CartSummaryResponse>> ClaimSession(
        Guid sessionId,
        [FromBody] ClaimSessionRequest request,
        CancellationToken ct)
    {
        var userId = currentUser.UserId ?? throw new UnauthorizedException("User is not authenticated.");
        return Ok(await claimService.ClaimSessionAsync(sessionId, request.ClaimCode, userId, ct));
    }

    [HttpGet("sessions/{sessionId:guid}/payment-methods")]
    [Authorize]
    public async Task<ActionResult<AvailablePaymentMethodsResponse>> GetSessionMethods(
        Guid sessionId,
        [FromQuery] string? channel = "mobile",
        CancellationToken ct = default)
    {
        var session = await sessions.GetByIdAsync(sessionId, ct)
            ?? throw new NotFoundException("Session", sessionId);
        if (!IsStaffOrAdmin() && session.UserId != currentUser.UserId)
            throw new ForbiddenException("You do not have access to this session.");

        return Ok(await paymentService.GetAvailableMethodsAsync(channel, sessionId, currentUser.UserId, ct));
    }

    [HttpPost("sessions/{sessionId:guid}/payments")]
    [Authorize]
    public async Task<ActionResult<PaymentInitiationResponse>> InitiateSessionPayment(
        Guid sessionId,
        [FromBody] InitiatePaymentRequest request,
        CancellationToken ct) =>
        Ok(await paymentService.InitiateSessionPaymentAsync(
            sessionId, request, currentUser.UserId, isDeviceOrAdmin: IsAdmin(), ct));

    [HttpGet("sessions/{sessionId:guid}/payments")]
    [Authorize]
    public async Task<ActionResult<IReadOnlyList<PaymentTransactionResponse>>> GetSessionPayments(
        Guid sessionId,
        CancellationToken ct) =>
        Ok(await paymentService.GetSessionPaymentsAsync(
            sessionId, currentUser.UserId, isStaffOrDevice: IsStaffOrAdmin(), ct));

    [HttpPost("sessions/{sessionId:guid}/payments/{paymentId:guid}/proof")]
    [Authorize]
    public async Task<ActionResult<PaymentTransactionResponse>> SubmitTransferProof(
        Guid sessionId,
        Guid paymentId,
        [FromBody] SubmitTransferProofRequest request,
        CancellationToken ct) =>
        Ok(await paymentService.SubmitTransferProofAsync(
            sessionId, paymentId, request, currentUser.UserId, isDeviceOrAdmin: IsAdmin(), ct));

    [HttpPost("sessions/{sessionId:guid}/payments/{paymentId:guid}/cancel")]
    [Authorize]
    public async Task<ActionResult<PaymentTransactionResponse>> CancelPayment(
        Guid sessionId,
        Guid paymentId,
        [FromBody] StaffPaymentDecisionRequest? request,
        CancellationToken ct) =>
        Ok(await paymentService.CancelPaymentAsync(
            sessionId, paymentId, currentUser.UserId, isDeviceOrAdmin: IsStaffOrAdmin(), request?.Notes, ct));

    [HttpGet("payments/{paymentId:guid}")]
    [Authorize]
    public async Task<ActionResult<PaymentTransactionResponse>> GetPayment(Guid paymentId, CancellationToken ct) =>
        Ok(await paymentService.GetPaymentAsync(paymentId, currentUser.UserId, isStaffOrAdmin: IsStaffOrAdmin(), ct));

    [HttpGet("payments/{paymentId:guid}/receipt")]
    [Authorize]
    public async Task<ActionResult<PaymentReceiptResponse>> GetReceipt(Guid paymentId, CancellationToken ct) =>
        Ok(await paymentService.GetReceiptAsync(paymentId, currentUser.UserId, isStaffOrAdmin: IsStaffOrAdmin(), ct));

    [HttpPost("payments/webhooks/transfer-inbox")]
    [AllowAnonymous]
    public async Task<ActionResult<TransferInboxResult>> ReceiveTransferInbox(
        [FromBody] TransferInboxRequest request,
        [FromHeader(Name = "X-Transfer-Secret")] string? transferSecret,
        CancellationToken ct) =>
        Ok(await paymentService.ProcessTransferInboxAsync(request, transferSecret, ct));

    [HttpPost("payments/webhooks/{providerKey}")]
    [AllowAnonymous]
    public async Task<ActionResult<ProviderWebhookResult>> ReceiveProviderWebhook(string providerKey, CancellationToken ct)
    {
        using var reader = new StreamReader(Request.Body, Encoding.UTF8);
        var rawBody = await reader.ReadToEndAsync(ct);
        var headers = Request.Headers.ToDictionary(
            h => h.Key,
            h => h.Value.ToString(),
            StringComparer.OrdinalIgnoreCase);

        return Ok(await paymentService.ProcessProviderWebhookAsync(providerKey, rawBody, headers, ct));
    }

    [HttpPost("payments/mock/{paymentId:guid}/complete")]
    [AllowAnonymous]
    public async Task<ActionResult<PaymentTransactionResponse>> CompleteMock(
        Guid paymentId,
        [FromBody] StaffPaymentDecisionRequest? request,
        CancellationToken ct) =>
        Ok(await paymentService.SimulateMockOutcomeAsync(paymentId, succeed: true, request?.Notes, ct));

    [HttpPost("payments/mock/{paymentId:guid}/fail")]
    [AllowAnonymous]
    public async Task<ActionResult<PaymentTransactionResponse>> FailMock(
        Guid paymentId,
        [FromBody] StaffPaymentDecisionRequest? request,
        CancellationToken ct) =>
        Ok(await paymentService.SimulateMockOutcomeAsync(paymentId, succeed: false, request?.Notes, ct));

    private bool IsAdmin() =>
        currentUser.Roles.Any(r => string.Equals(r, UserRoles.Admin, StringComparison.OrdinalIgnoreCase));

    private bool IsStaffOrAdmin() =>
        currentUser.Roles.Any(r =>
            string.Equals(r, UserRoles.Admin, StringComparison.OrdinalIgnoreCase)
            || string.Equals(r, UserRoles.Staff, StringComparison.OrdinalIgnoreCase));
}
