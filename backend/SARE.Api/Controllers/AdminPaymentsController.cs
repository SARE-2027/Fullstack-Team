using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SARE.Api.Authorization;
using SARE.Application.Common.Interfaces;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Application.DTOs.Payments;

namespace SARE.Api.Controllers;

[ApiController]
[Route("api/v1/admin/payments")]
[Authorize(Policy = AuthorizationPolicies.Admin)]
public sealed class AdminPaymentsController(
    IPaymentService paymentService,
    ICurrentUserService currentUser) : ControllerBase
{
    [HttpGet("needs-review")]
    public async Task<ActionResult<IReadOnlyList<PaymentTransactionResponse>>> GetNeedsReview(CancellationToken ct) =>
        Ok(await paymentService.GetNeedsReviewPaymentsAsync(ct));

    [HttpPost("{paymentId:guid}/resolve-review")]
    public async Task<ActionResult<PaymentTransactionResponse>> ResolveReview(
        Guid paymentId,
        [FromBody] ResolveReviewPaymentRequest request,
        CancellationToken ct) =>
        Ok(await paymentService.ResolveReviewPaymentAsync(
            paymentId, currentUser.UserId.GetValueOrDefault(), request, ct));
}
