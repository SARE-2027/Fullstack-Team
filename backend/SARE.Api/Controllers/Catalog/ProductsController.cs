using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SARE.Api.Authorization;
using SARE.Application.Common.DTOs;
using SARE.Application.DTOs.Catalog;
using SARE.Application.Services;

namespace SARE.Api.Controllers.Catalog;

[ApiController]
[Route("api/v1/products")]
public sealed class ProductsController(ProductService service) : ControllerBase
{
    [HttpGet]
    [AllowAnonymous]
    public async Task<ActionResult<PagedResponse<ProductSummaryResponse>>> GetPublicPage(
        [FromQuery] ProductQuery query, CancellationToken cancellationToken) =>
        Ok(await service.GetPublicPageAsync(query, cancellationToken));

    [HttpGet("{productId:guid}")]
    [AllowAnonymous]
    public async Task<ActionResult<ProductPublicDetailResponse>> GetPublicById(
        Guid productId, CancellationToken cancellationToken) =>
        Ok(await service.GetPublicByIdAsync(productId, cancellationToken));

    [HttpGet("manage")]
    [Authorize(Policy = AuthorizationPolicies.CatalogRead)]
    public async Task<ActionResult<PagedResponse<ProductResponse>>> GetManagedPage(
        [FromQuery] AdminProductQuery query, CancellationToken cancellationToken) =>
        Ok(await service.GetPageAsync(query, cancellationToken));

    [HttpGet("{productId:guid}/manage")]
    [Authorize(Policy = AuthorizationPolicies.CatalogRead)]
    public async Task<ActionResult<ProductDetailResponse>> GetManagedById(
        Guid productId, CancellationToken cancellationToken) =>
        Ok(await service.GetByIdAsync(productId, cancellationToken));

    [HttpPost]
    [Authorize(Policy = AuthorizationPolicies.CatalogManage)]
    public async Task<ActionResult<ProductResponse>> Create(
        [FromBody] ProductRequest request, CancellationToken cancellationToken)
    {
        var product = await service.CreateAsync(request, cancellationToken);
        return CreatedAtAction(nameof(GetManagedById), new { productId = product.Id }, product);
    }

    [HttpPut("{productId:guid}")]
    [Authorize(Policy = AuthorizationPolicies.CatalogManage)]
    public async Task<ActionResult<ProductResponse>> Update(
        Guid productId, [FromBody] ProductRequest request, CancellationToken cancellationToken) =>
        Ok(await service.UpdateAsync(productId, request, cancellationToken));

    [HttpPatch("{productId:guid}/status")]
    [Authorize(Policy = AuthorizationPolicies.CatalogManage)]
    public async Task<ActionResult<ProductResponse>> SetStatus(
        Guid productId, [FromBody] ProductStatusRequest request, CancellationToken cancellationToken) =>
        Ok(await service.SetStatusAsync(productId, request, cancellationToken));
}
