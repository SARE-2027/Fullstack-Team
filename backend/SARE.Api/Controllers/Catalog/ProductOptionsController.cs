using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SARE.Api.Authorization;
using SARE.Application.DTOs.Catalog;
using SARE.Application.Services;

namespace SARE.Api.Controllers.Catalog;

[ApiController]
[Route("api/v1/products/{productId:guid}/options")]
public sealed class ProductOptionsController(ProductOptionService service) : ControllerBase
{
    [HttpGet]
    [AllowAnonymous]
    public async Task<ActionResult<IReadOnlyList<ProductOptionResponse>>> GetPublicOptions(
        Guid productId, CancellationToken ct) =>
        Ok(await service.GetPublicOptionsAsync(productId, ct));

    [HttpGet("{optionId:guid}")]
    [AllowAnonymous]
    public async Task<ActionResult<ProductOptionResponse>> GetPublicOption(
        Guid productId, Guid optionId, CancellationToken ct) =>
        Ok(await service.GetPublicOptionAsync(productId, optionId, ct));

    [HttpGet("{optionId:guid}/values")]
    [AllowAnonymous]
    public async Task<ActionResult<IReadOnlyList<ProductOptionValueResponse>>> GetPublicValues(
        Guid productId, Guid optionId, CancellationToken ct) =>
        Ok(await service.GetPublicValuesAsync(productId, optionId, ct));

    [HttpGet("{optionId:guid}/values/{valueId:guid}")]
    [AllowAnonymous]
    public async Task<ActionResult<ProductOptionValueResponse>> GetPublicValue(
        Guid productId, Guid optionId, Guid valueId, CancellationToken ct) =>
        Ok(await service.GetPublicValueAsync(productId, optionId, valueId, ct));

    [HttpGet("manage")]
    [Authorize(Policy = AuthorizationPolicies.CatalogRead)]
    public async Task<ActionResult<IReadOnlyList<ProductOptionResponse>>> GetManagedOptions(
        Guid productId, CancellationToken ct) =>
        Ok(await service.GetOptionsAsync(productId, ct));

    [HttpGet("{optionId:guid}/manage")]
    [Authorize(Policy = AuthorizationPolicies.CatalogRead)]
    public async Task<ActionResult<ProductOptionResponse>> GetManagedOption(
        Guid productId, Guid optionId, CancellationToken ct) =>
        Ok(await service.GetOptionAsync(productId, optionId, ct));

    [HttpGet("{optionId:guid}/values/manage")]
    [Authorize(Policy = AuthorizationPolicies.CatalogRead)]
    public async Task<ActionResult<IReadOnlyList<ProductOptionValueResponse>>> GetManagedValues(
        Guid productId, Guid optionId, CancellationToken ct) =>
        Ok(await service.GetValuesAsync(productId, optionId, ct));

    [HttpGet("{optionId:guid}/values/{valueId:guid}/manage")]
    [Authorize(Policy = AuthorizationPolicies.CatalogRead)]
    public async Task<ActionResult<ProductOptionValueResponse>> GetManagedValue(
        Guid productId, Guid optionId, Guid valueId, CancellationToken ct) =>
        Ok(await service.GetValueAsync(productId, optionId, valueId, ct));

    [HttpPost]
    [Authorize(Policy = AuthorizationPolicies.CatalogManage)]
    public async Task<ActionResult<ProductOptionResponse>> CreateOption(
        Guid productId, ProductOptionRequest request, CancellationToken ct)
    {
        var option = await service.CreateOptionAsync(productId, request, ct);
        return CreatedAtAction(nameof(GetManagedOption), new { productId, optionId = option.Id }, option);
    }

    [HttpPost("with-values")]
    [Authorize(Policy = AuthorizationPolicies.CatalogManage)]
    public async Task<ActionResult<ProductOptionResponse>> CreateOptionWithValues(
        Guid productId,
        CreateProductOptionWithValuesRequest request,
        CancellationToken ct)
    {
        var option = await service.CreateOptionWithValuesAsync(productId, request, ct);
        return CreatedAtAction(nameof(GetManagedOption), new { productId, optionId = option.Id }, option);
    }

    [HttpPut("{optionId:guid}")]
    [Authorize(Policy = AuthorizationPolicies.CatalogManage)]
    public async Task<ActionResult<ProductOptionResponse>> UpdateOption(
        Guid productId, Guid optionId, ProductOptionRequest request, CancellationToken ct) =>
        Ok(await service.UpdateOptionAsync(productId, optionId, request, ct));

    [HttpDelete("{optionId:guid}")]
    [Authorize(Policy = AuthorizationPolicies.CatalogManage)]
    public async Task<IActionResult> DeleteOption(Guid productId, Guid optionId, CancellationToken ct)
    {
        await service.DeleteOptionAsync(productId, optionId, ct);
        return NoContent();
    }

    [HttpPost("{optionId:guid}/values")]
    [Authorize(Policy = AuthorizationPolicies.CatalogManage)]
    public async Task<ActionResult<ProductOptionValueResponse>> CreateValue(
        Guid productId, Guid optionId, ProductOptionValueRequest request, CancellationToken ct)
    {
        var value = await service.CreateValueAsync(productId, optionId, request, ct);
        return CreatedAtAction(nameof(GetManagedValue), new { productId, optionId, valueId = value.Id }, value);
    }

    [HttpPut("{optionId:guid}/values/{valueId:guid}")]
    [Authorize(Policy = AuthorizationPolicies.CatalogManage)]
    public async Task<ActionResult<ProductOptionValueResponse>> UpdateValue(
        Guid productId, Guid optionId, Guid valueId, ProductOptionValueRequest request, CancellationToken ct) =>
        Ok(await service.UpdateValueAsync(productId, optionId, valueId, request, ct));

    [HttpDelete("{optionId:guid}/values/{valueId:guid}")]
    [Authorize(Policy = AuthorizationPolicies.CatalogManage)]
    public async Task<IActionResult> DeleteValue(Guid productId, Guid optionId, Guid valueId, CancellationToken ct)
    {
        await service.DeleteValueAsync(productId, optionId, valueId, ct);
        return NoContent();
    }
}
