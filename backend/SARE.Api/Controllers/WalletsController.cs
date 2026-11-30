using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SARE.Api.Authorization;
using SARE.Application.Common.Exceptions;
using SARE.Application.Common.Interfaces;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Application.DTOs.Payments;

namespace SARE.Api.Controllers;

[ApiController]
[Route("api/v1")]
public sealed class WalletsController(
    IWalletService walletService,
    IPaymentService paymentService,
    ICurrentUserService currentUser) : ControllerBase
{
    [HttpGet("wallets/me")]
    [Authorize]
    public async Task<ActionResult<WalletResponse>> GetMyWallet([FromQuery] int limit = 25, CancellationToken ct = default)
    {
        var userId = currentUser.UserId ?? throw new UnauthorizedException("User is not authenticated.");
        return Ok(await walletService.GetWalletAsync(userId, limit, ct));
    }

    [HttpPost("wallets/me/topup")]
    [Authorize]
    public async Task<ActionResult<PaymentTransactionResponse>> TopUpMyWallet(
        [FromBody] WalletTopUpRequest request,
        CancellationToken ct)
    {
        var userId = currentUser.UserId ?? throw new UnauthorizedException("User is not authenticated.");
        return Ok(await paymentService.InitiateWalletTopUpAsync(userId, request, ct));
    }

    [HttpGet("admin/wallets/{userId:guid}")]
    [Authorize(Policy = AuthorizationPolicies.CatalogRead)]
    public async Task<ActionResult<WalletResponse>> GetUserWallet(
        Guid userId,
        [FromQuery] int limit = 25,
        CancellationToken ct = default) =>
        Ok(await walletService.GetWalletAsync(userId, limit, ct));

    [HttpPost("admin/wallets/{userId:guid}/topup")]
    [Authorize(Policy = AuthorizationPolicies.CatalogRead)]
    public async Task<ActionResult<WalletResponse>> AdminCashTopUp(
        Guid userId,
        [FromBody] AdminWalletTopUpRequest request,
        CancellationToken ct) =>
        Ok(await walletService.AdminCashTopUpAsync(
            userId, request, currentUser.UserId.GetValueOrDefault(), ct));
}
