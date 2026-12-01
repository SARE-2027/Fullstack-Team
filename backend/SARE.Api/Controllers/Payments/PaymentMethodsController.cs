using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SARE.Api.Authorization;
using SARE.Application.Common.Interfaces;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Application.DTOs.Payments;

namespace SARE.Api.Controllers.Payments;

[ApiController]
[Route("api/v1/payment-methods")]
public sealed class PaymentMethodsController(
    IPaymentService paymentService,
    IPaymentMethodAdminService adminService,
    ICurrentUserService currentUser) : ControllerBase
{
    [HttpGet]
    [AllowAnonymous]
    public async Task<ActionResult<AvailablePaymentMethodsResponse>> GetAvailable(
        [FromQuery] string? channel = null,
        CancellationToken ct = default) =>
        Ok(await paymentService.GetAvailableMethodsAsync(channel, sessionId: null, currentUser.UserId, ct));

    [HttpGet("manage")]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    public async Task<ActionResult<IReadOnlyList<PaymentMethodAdminResponse>>> GetAll(CancellationToken ct) =>
        Ok(await adminService.GetAllAsync(ct));

    [HttpGet("{code}")]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    public async Task<ActionResult<PaymentMethodAdminResponse>> GetByCode(string code, CancellationToken ct) =>
        Ok(await adminService.GetByCodeAsync(code, ct));

    [HttpPost]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    public async Task<ActionResult<PaymentMethodAdminResponse>> Create(
        [FromBody] CreatePaymentMethodRequest request,
        CancellationToken ct)
    {
        var method = await adminService.CreateAsync(request, ct);
        return CreatedAtAction(nameof(GetByCode), new { code = method.Code }, method);
    }

    [HttpPut("{code}")]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    public async Task<ActionResult<PaymentMethodAdminResponse>> Update(
        string code,
        [FromBody] UpdatePaymentMethodRequest request,
        CancellationToken ct) =>
        Ok(await adminService.UpdateAsync(code, request, ct));

    [HttpPatch("{code}/status")]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    public async Task<ActionResult<PaymentMethodAdminResponse>> UpdateStatus(
        string code,
        [FromBody] UpdatePaymentMethodStatusRequest request,
        CancellationToken ct) =>
        Ok(await adminService.UpdateStatusAsync(code, request, ct));
}
