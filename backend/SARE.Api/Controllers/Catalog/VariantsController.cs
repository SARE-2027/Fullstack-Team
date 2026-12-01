using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SARE.Api.Authorization;
using SARE.Application.Common.DTOs;
using SARE.Application.DTOs.Catalog;
using SARE.Application.Services;

namespace SARE.Api.Controllers.Catalog;

[ApiController]
[Route("api/v1")]
public sealed class VariantsController(ProductVariantService service) : ControllerBase
{
    [HttpGet("variants")]
    [AllowAnonymous]
    public async Task<ActionResult<PagedResponse<VariantLookupResponse>>> GetPublicPage(
        [FromQuery] VariantQuery query, CancellationToken ct) =>
        Ok(await service.GetPublicPageAsync(query, ct));

    [HttpGet("variants/{variantId:guid}")]
    [AllowAnonymous]
    public async Task<ActionResult<VariantLookupResponse>> GetPublicById(
        Guid variantId, CancellationToken ct) =>
        Ok(await service.GetPublicByIdAsync(variantId, ct));

    [HttpGet("variants/by-barcode/{barcode}")]
    [AllowAnonymous]
    public async Task<ActionResult<VariantLookupResponse>> GetPublicByBarcode(
        [FromRoute] string barcode, CancellationToken ct) =>
        Ok(await service.GetPublicByBarcodeAsync(barcode, ct));

    [HttpGet("variants/by-barcode")]
    [AllowAnonymous]
    public async Task<ActionResult<VariantLookupResponse>> LookupPublic(
        [FromQuery] string barcode, CancellationToken ct) =>
        Ok(await service.GetPublicByBarcodeAsync(barcode, ct));

    [HttpGet("products/{productId:guid}/variants")]
    [AllowAnonymous]
    public async Task<ActionResult<PagedResponse<VariantLookupResponse>>> GetPublicForProduct(
        Guid productId, [FromQuery] VariantQuery query, CancellationToken ct) =>
        Ok(await service.GetPublicForProductAsync(productId, query, ct));

    [HttpGet("variants/manage")]
    [Authorize(Policy = AuthorizationPolicies.CatalogRead)]
    public async Task<ActionResult<PagedResponse<ProductVariantResponse>>> GetManagedPage(
        [FromQuery] AdminVariantQuery query, CancellationToken ct) =>
        Ok(await service.GetPageAsync(query, ct));

    [HttpGet("variants/{variantId:guid}/manage")]
    [Authorize(Policy = AuthorizationPolicies.CatalogRead)]
    public async Task<ActionResult<ProductVariantResponse>> GetManagedById(
        Guid variantId, CancellationToken ct) =>
        Ok(await service.GetByIdAsync(variantId, ct));

    [HttpGet("variants/by-barcode/{barcode}/manage")]
    [Authorize(Policy = AuthorizationPolicies.CatalogRead)]
    public async Task<ActionResult<ProductVariantResponse>> GetManagedByBarcode(
        [FromRoute] string barcode, CancellationToken ct) =>
        Ok(await service.GetByBarcodeAsync(barcode, ct));

    [HttpGet("variants/by-barcode/manage")]
    [Authorize(Policy = AuthorizationPolicies.CatalogRead)]
    public async Task<ActionResult<ProductVariantResponse>> LookupManaged(
        [FromQuery] string barcode, CancellationToken ct) =>
        Ok(await service.GetByBarcodeAsync(barcode, ct));

    [HttpGet("products/{productId:guid}/variants/manage")]
    [Authorize(Policy = AuthorizationPolicies.CatalogRead)]
    public async Task<ActionResult<PagedResponse<ProductVariantResponse>>> GetManagedForProduct(
        Guid productId, [FromQuery] AdminVariantQuery query, CancellationToken ct) =>
        Ok(await service.GetForProductAsync(productId, query, ct));

    [HttpPost("products/{productId:guid}/variants")]
    [Authorize(Policy = AuthorizationPolicies.CatalogManage)]
    public async Task<ActionResult<ProductVariantResponse>> Create(
        Guid productId, VariantRequest request, CancellationToken ct)
    {
        var variant = await service.CreateAsync(productId, request, ct);
        return CreatedAtAction(nameof(GetManagedById), new { variantId = variant.Id }, variant);
    }

    [HttpPut("products/{productId:guid}/variants/{variantId:guid}")]
    [Authorize(Policy = AuthorizationPolicies.CatalogManage)]
    public async Task<ActionResult<ProductVariantResponse>> Update(
        Guid productId, Guid variantId, VariantRequest request, CancellationToken ct) =>
        Ok(await service.UpdateAsync(productId, variantId, request, ct));

    [HttpPatch("products/{productId:guid}/variants/{variantId:guid}/status")]
    [Authorize(Policy = AuthorizationPolicies.CatalogManage)]
    public async Task<ActionResult<ProductVariantResponse>> SetStatus(
        Guid productId, Guid variantId, VariantStatusRequest request, CancellationToken ct) =>
        Ok(await service.SetStatusAsync(productId, variantId, request, ct));
}
