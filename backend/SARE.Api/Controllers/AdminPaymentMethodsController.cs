using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SARE.Api.Authorization;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Application.DTOs.Payments;

namespace SARE.Api.Controllers;

[ApiController]
[Route("api/v1/admin/payment-methods")]
[Authorize(Policy = AuthorizationPolicies.Admin)]
public sealed class AdminPaymentMethodsController(IPaymentMethodAdminService service) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<PaymentMethodAdminResponse>>> GetAll(CancellationToken ct) =>
        Ok(await service.GetAllAsync(ct));

    [HttpGet("{code}")]
    public async Task<ActionResult<PaymentMethodAdminResponse>> GetByCode(string code, CancellationToken ct) =>
        Ok(await service.GetByCodeAsync(code, ct));

    [HttpPost]
    public async Task<ActionResult<PaymentMethodAdminResponse>> Create(
        [FromBody] CreatePaymentMethodRequest request,
        CancellationToken ct)
    {
        var method = await service.CreateAsync(request, ct);
        return CreatedAtAction(nameof(GetByCode), new { code = method.Code }, method);
    }

    [HttpPut("{code}")]
    public async Task<ActionResult<PaymentMethodAdminResponse>> Update(
        string code,
        [FromBody] UpdatePaymentMethodRequest request,
        CancellationToken ct) =>
        Ok(await service.UpdateAsync(code, request, ct));

    [HttpPatch("{code}/status")]
    public async Task<ActionResult<PaymentMethodAdminResponse>> UpdateStatus(
        string code,
        [FromBody] UpdatePaymentMethodStatusRequest request,
        CancellationToken ct) =>
        Ok(await service.UpdateStatusAsync(code, request, ct));
}
