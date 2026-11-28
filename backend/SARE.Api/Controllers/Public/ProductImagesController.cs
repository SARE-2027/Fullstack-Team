using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SARE.Application.Common.Interfaces;

namespace SARE.Api.Controllers.Public;

[ApiController]
[Route("api/v1/product-images")]
[AllowAnonymous]
public sealed class ProductImagesController(IProductImageStore store) : ControllerBase
{
    [HttpGet("{fileName}")]
    public async Task<IActionResult> GetImage(string fileName, CancellationToken cancellationToken)
    {
        var image = await store.OpenAsync(fileName, cancellationToken);
        if (image is null) return NotFound();
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(image.Content, image.ContentType);
    }
}
