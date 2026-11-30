using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SARE.Api.Authorization;
using SARE.Application.Common.Interfaces;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Application.DTOs.Payments;

namespace SARE.Api.Controllers;

[ApiController]
[Route("api/v1/staff/payments")]
[Authorize(Policy = AuthorizationPolicies.CatalogRead)]
public sealed class StaffPaymentsController(
    IPaymentService paymentService,
    ICurrentUserService currentUser) : ControllerBase
{
    [HttpGet("pending")]
    public async Task<ActionResult<IReadOnlyList<CashierQueueItemResponse>>> GetPendingQueue(CancellationToken ct) =>
        Ok(await paymentService.GetCashierPendingQueueAsync(ct));

    [HttpGet("by-reference/{referenceCode}")]
    public async Task<ActionResult<CashierQueueItemResponse>> GetByReference(string referenceCode, CancellationToken ct) =>
        Ok(await paymentService.GetCashierPaymentByReferenceAsync(referenceCode, ct));

    [HttpPost("{paymentId:guid}/confirm")]
    public async Task<ActionResult<PaymentTransactionResponse>> Confirm(
        Guid paymentId,
        [FromBody] StaffPaymentDecisionRequest? request,
        CancellationToken ct) =>
        Ok(await paymentService.ConfirmCashierPaymentAsync(
            paymentId, currentUser.UserId.GetValueOrDefault(), request, ct));

    [HttpPost("{paymentId:guid}/reject")]
    public async Task<ActionResult<PaymentTransactionResponse>> Reject(
        Guid paymentId,
        [FromBody] StaffPaymentDecisionRequest? request,
        CancellationToken ct) =>
        Ok(await paymentService.RejectCashierPaymentAsync(
            paymentId, currentUser.UserId.GetValueOrDefault(), request, ct));
}
