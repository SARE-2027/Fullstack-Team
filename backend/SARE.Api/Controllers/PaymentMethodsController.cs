using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SARE.Application.Common.Interfaces;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Application.DTOs.Payments;

namespace SARE.Api.Controllers;

[ApiController]
[Route("api/v1/payment-methods")]
[AllowAnonymous]
public sealed class PaymentMethodsController(
    IPaymentService paymentService,
    ICurrentUserService currentUser) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<AvailablePaymentMethodsResponse>> GetAvailable(
        [FromQuery] string? channel = null,
        CancellationToken ct = default) =>
        Ok(await paymentService.GetAvailableMethodsAsync(channel, sessionId: null, currentUser.UserId, ct));
}
