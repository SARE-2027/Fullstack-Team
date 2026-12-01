using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SARE.Api.Authorization;
using SARE.Application.Common.DTOs;
using SARE.Application.DTOs.Catalog;
using SARE.Application.Services;

namespace SARE.Api.Controllers.Catalog;

[ApiController]
[Route("api/v1/categories")]
public sealed class CategoriesController(CategoryService service) : ControllerBase
{
    [HttpGet]
    [AllowAnonymous]
    public async Task<ActionResult<PagedResponse<CategorySummaryResponse>>> GetPublicPage(
        [FromQuery] CategoryQuery query, CancellationToken cancellationToken) =>
        Ok(await service.GetPublicPageAsync(query, cancellationToken));

    [HttpGet("{categoryId:guid}")]
    [AllowAnonymous]
    public async Task<ActionResult<CategorySummaryResponse>> GetPublicById(
        Guid categoryId, CancellationToken cancellationToken) =>
        Ok(await service.GetPublicByIdAsync(categoryId, cancellationToken));

    [HttpGet("manage")]
    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public async Task<ActionResult<PagedResponse<CategoryResponse>>> GetManagedPage(
        [FromQuery] CategoryQuery query, CancellationToken cancellationToken) =>
        Ok(await service.GetPageAsync(query, cancellationToken));

    [HttpGet("{categoryId:guid}/manage")]
    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public async Task<ActionResult<CategoryResponse>> GetManagedById(
        Guid categoryId, CancellationToken cancellationToken) =>
        Ok(await service.GetByIdAsync(categoryId, cancellationToken));

    [HttpPost]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    public async Task<ActionResult<CategoryResponse>> Create(
        [FromBody] CategoryRequest request, CancellationToken cancellationToken)
    {
        var category = await service.CreateAsync(request, cancellationToken);
        return CreatedAtAction(nameof(GetManagedById), new { categoryId = category.Id }, category);
    }

    [HttpPut("{categoryId:guid}")]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    public async Task<ActionResult<CategoryResponse>> Update(
        Guid categoryId, [FromBody] CategoryRequest request, CancellationToken cancellationToken) =>
        Ok(await service.UpdateAsync(categoryId, request, cancellationToken));

    [HttpDelete("{categoryId:guid}")]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    public async Task<IActionResult> Delete(Guid categoryId, CancellationToken cancellationToken)
    {
        await service.DeleteAsync(categoryId, cancellationToken);
        return NoContent();
    }
}
