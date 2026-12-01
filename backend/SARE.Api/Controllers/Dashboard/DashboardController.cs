using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SARE.Api.Authorization;
using SARE.Application.Common.Interfaces;
using SARE.Application.DTOs.Cart;
using SARE.Application.DTOs.Catalog;
using SARE.Application.DTOs.Shelves;
using SARE.Application.Services;

namespace SARE.Api.Controllers.Dashboard;

[ApiController]
[Route("api/v1/dashboard")]
[Authorize(Policy = AuthorizationPolicies.CatalogRead)]
public sealed class DashboardController(
    CatalogDashboardService service,
    ProductService products,
    IShelfService shelves,
    ICartService carts) : ControllerBase
{
    [HttpGet("summary")]
    public async Task<ActionResult<CatalogDashboardResponse>> GetSummary(CancellationToken cancellationToken) =>
        Ok(await service.GetSummaryAsync(cancellationToken));

    [HttpGet("products/summary")]
    public async Task<ActionResult<ProductDashboardResponse>> GetProductsSummary(CancellationToken cancellationToken) =>
        Ok(await products.GetDashboardAsync(cancellationToken));

    [HttpGet("shelves/summary")]
    public async Task<ActionResult<ShelfDashboardSummaryResponse>> GetShelvesSummary(CancellationToken cancellationToken) =>
        Ok(await shelves.GetDashboardSummaryAsync(cancellationToken));

    [HttpGet("carts/summary")]
    public async Task<ActionResult<CartDashboardSummaryResponse>> GetCartsSummary(CancellationToken cancellationToken) =>
        Ok(await carts.GetDashboardSummaryAsync(cancellationToken));
}
