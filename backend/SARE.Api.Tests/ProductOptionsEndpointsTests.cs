using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using SARE.Application.DTOs.Catalog;
using SARE.Domain.Catalog;

namespace SARE.Api.Tests;

public sealed class ProductOptionsEndpointsTests : IAsyncLifetime
{
    private readonly CatalogApiFactory _factory = new();
    private HttpClient _client = null!;
    private readonly Guid _productId = Guid.NewGuid();
    private string Route => $"/api/v1/products/{_productId}/options";
    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient();
        SetRole("admin");
        await _factory.InDatabaseAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            var category = new Category { Id = Guid.NewGuid(), NameAr = "سناكس", NameEn = "Snacks" };
            db.Categories.Add(category);
            db.Products.Add(new Product { Id = _productId, CategoryId = category.Id, NameAr = "شيبسي", NameEn = "Chips" });
            await db.SaveChangesAsync();
        });
    }
    public async Task DisposeAsync() { _client.Dispose(); await _factory.DisposeAsync(); }

    [Fact]
    public async Task OptionWithValuesIsCreatedTogetherAndItsValuesCanBeSelectedImmediately()
    {
        var request = new CreateProductOptionWithValuesRequest(" اللون ", " Color ",
        [
            new ProductOptionValueRequest(" أحمر ", " Red "),
            new ProductOptionValueRequest(" أزرق ", " Blue ")
        ]);

        var response = await _client.PostAsJsonAsync($"{Route}/with-values", request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var option = (await response.Content.ReadFromJsonAsync<ProductOptionResponse>())!;
        Assert.Equal("Color", option.NameEn);
        Assert.Equal("اللون", option.NameAr);
        Assert.Equal(2, option.Values.Count);
        Assert.All(option.Values, value => Assert.NotEqual(Guid.Empty, value.Id));
        Assert.Equal("Red", option.Values[0].ValueEn);
        Assert.Equal("أحمر", option.Values[0].ValueAr);
        Assert.Equal($"{Route}/{option.Id}/manage", response.Headers.Location!.AbsolutePath);
        var saved = (await _client.GetFromJsonAsync<ProductOptionResponse>(response.Headers.Location))!;
        Assert.Equal(option.Values.Select(value => value.Id).Order(), saved.Values.Select(value => value.Id).Order());

        var variantResponse = await _client.PostAsJsonAsync($"/api/v1/products/{_productId}/variants",
            new VariantRequest("WITH-VALUES", 100, 50, true, [option.Values[0].Id]));
        Assert.Equal(HttpStatusCode.Created, variantResponse.StatusCode);
        var variant = (await variantResponse.Content.ReadFromJsonAsync<ProductVariantResponse>())!;
        Assert.Equal(option.Values[0].Id, Assert.Single(variant.Options).SelectedValueId);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("null-entry")]
    [InlineData("invalid-value")]
    [InlineData("invalid-name")]
    public async Task InvalidCombinedRequestNeverCreatesAnOptionOrPartialValues(string invalidPart)
    {
        IReadOnlyList<ProductOptionValueRequest>? values = invalidPart switch
        {
            "missing" => null,
            "empty" => [],
            "null-entry" => [new("أحمر", "Red"), null!],
            "invalid-value" => [new("أحمر", "Red"), new("أزرق", " ")],
            _ => [new("أحمر", "Red")]
        };
        var request = new CreateProductOptionWithValuesRequest(
            "اللون", invalidPart == "invalid-name" ? " " : "Color", values);

        var response = await _client.PostAsJsonAsync($"{Route}/with-values", request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await _factory.InDatabaseAsync(async db =>
        {
            Assert.Empty(await db.ProductOptions.ToListAsync());
            Assert.Empty(await db.ProductOptionValues.ToListAsync());
        });
    }

    [Fact]
    public async Task CombinedCreateRollsBackOnParentWriteConflictAndRejectsMissingProduct()
    {
        var request = new CreateProductOptionWithValuesRequest("اللون", "Color", [new("أحمر", "Red")]);
        _factory.SimulateCatalogWriteRace = true;
        Assert.Equal(HttpStatusCode.Conflict,
            (await _client.PostAsJsonAsync($"{Route}/with-values", request)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await _client.PostAsJsonAsync($"/api/v1/products/{Guid.NewGuid()}/options/with-values", request)).StatusCode);
        await _factory.InDatabaseAsync(async db =>
        {
            Assert.Empty(await db.ProductOptions.ToListAsync());
            Assert.Empty(await db.ProductOptionValues.ToListAsync());
        });
    }

    [Fact]
    public async Task OptionsAndValuesSupportFullLifecycleAndLocations()
    {
        var create = await _client.PostAsJsonAsync(Route, new ProductOptionRequest(" الحجم ", " Size "));
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var option = (await create.Content.ReadFromJsonAsync<ProductOptionResponse>())!;
        Assert.Equal("Size", option.NameEn);
        Assert.Equal($"{Route}/{option.Id}/manage", create.Headers.Location!.AbsolutePath);
        Assert.Equal(option.Id, (await _client.GetFromJsonAsync<ProductOptionResponse>(create.Headers.Location))!.Id);
        Assert.Single((await _client.GetFromJsonAsync<List<ProductOptionResponse>>($"{Route}/manage"))!);
        Assert.Equal(HttpStatusCode.OK, (await _client.PutAsJsonAsync($"{Route}/{option.Id}", new ProductOptionRequest("حجم العبوة", "Pack size"))).StatusCode);
        var valuesRoute = $"{Route}/{option.Id}/values";
        var valueCreate = await _client.PostAsJsonAsync(valuesRoute, new ProductOptionValueRequest(" صغير ", " Small "));
        Assert.Equal(HttpStatusCode.Created, valueCreate.StatusCode);
        var value = (await valueCreate.Content.ReadFromJsonAsync<ProductOptionValueResponse>())!;
        Assert.Equal("Small", value.ValueEn);
        Assert.Equal($"{valuesRoute}/{value.Id}/manage", valueCreate.Headers.Location!.AbsolutePath);
        Assert.Equal(value, await _client.GetFromJsonAsync<ProductOptionValueResponse>(valueCreate.Headers.Location));
        Assert.Single((await _client.GetFromJsonAsync<List<ProductOptionValueResponse>>($"{valuesRoute}/manage"))!);
        Assert.Equal(HttpStatusCode.OK, (await _client.PutAsJsonAsync($"{valuesRoute}/{value.Id}", new ProductOptionValueRequest("كبير", "Large"))).StatusCode);
        Assert.Equal("Large", (await _client.GetFromJsonAsync<ProductOptionValueResponse>($"{valuesRoute}/{value.Id}/manage"))!.ValueEn);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"{valuesRoute}/{value.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"{valuesRoute}/{value.Id}/manage")).StatusCode);
        // Removing an unused option also removes its remaining values through the configured cascade.
        await _client.PostAsJsonAsync(valuesRoute, new ProductOptionValueRequest("وسط", "Medium"));
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"{Route}/{option.Id}")).StatusCode);
        await _factory.InDatabaseAsync(async db => Assert.Equal(0, await db.ProductOptionValues.CountAsync()));
    }

    [Fact]
    public async Task OwnershipUsedValueDeletionAndPublicVisibilityAreEnforced()
    {
        var option = (await (await _client.PostAsJsonAsync(Route, new ProductOptionRequest("الحجم", "Size"))).Content.ReadFromJsonAsync<ProductOptionResponse>())!;
        var valuesRoute = $"{Route}/{option.Id}/values";
        var used = (await (await _client.PostAsJsonAsync(valuesRoute, new ProductOptionValueRequest("صغير", "Small"))).Content.ReadFromJsonAsync<ProductOptionValueResponse>())!;
        var unused = (await (await _client.PostAsJsonAsync(valuesRoute, new ProductOptionValueRequest("كبير", "Large"))).Content.ReadFromJsonAsync<ProductOptionValueResponse>())!;
        await _factory.InDatabaseAsync(async db =>
        {
            var variant = new ProductVariant { Id = Guid.NewGuid(), ProductId = _productId, Barcode = "chips", PriceMinor = 500, WeightG = 100 };
            db.ProductVariants.Add(variant);
            db.VariantOptionValues.Add(new VariantOptionValue { VariantId = variant.Id, OptionValueId = used.Id });
            var parent = await db.Products.FindAsync(_productId);
            db.Products.Add(new Product { Id = Guid.NewGuid(), CategoryId = parent!.CategoryId, NameAr = "آخر", NameEn = "Other" });
            await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.Conflict, (await _client.DeleteAsync($"{valuesRoute}/{used.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.DeleteAsync($"{Route}/{option.Id}")).StatusCode);
        Guid otherId = default;
        await _factory.InDatabaseAsync(async db => { otherId = (await db.Products.FirstAsync(product => product.Id != _productId)).Id; });
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/v1/products/{otherId}/options/{option.Id}/manage")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.DeleteAsync($"/api/v1/products/{otherId}/options/{option.Id}/values/{used.Id}")).StatusCode);
        SetRole(null);
        Assert.Single((await _client.GetFromJsonAsync<List<ProductOptionResponse>>(Route))!);
        Assert.Single((await _client.GetFromJsonAsync<ProductOptionResponse>($"{Route}/{option.Id}"))!.Values);
        Assert.Single((await _client.GetFromJsonAsync<List<ProductOptionValueResponse>>($"{Route}/{option.Id}/values"))!);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"{Route}/{option.Id}/values/{used.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"{Route}/{option.Id}/values/{unused.Id}")).StatusCode);
        SetRole("staff");
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"{Route}/manage")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"{Route}/{option.Id}/manage")).StatusCode);
        Assert.Equal(2, (await _client.GetFromJsonAsync<List<ProductOptionValueResponse>>($"{Route}/{option.Id}/values/manage"))!.Count);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"{Route}/{option.Id}/values/{unused.Id}/manage")).StatusCode);
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("customer", HttpStatusCode.Forbidden)]
    [InlineData("staff", HttpStatusCode.Forbidden)]
    public async Task EveryManagementRouteRequiresAdmin(string? role, HttpStatusCode expected)
    {
        SetRole(role);
        var optionId = Guid.NewGuid(); var valueId = Guid.NewGuid();
        var options = new[] { ("POST", Route), ("POST", $"{Route}/with-values"), ("PUT", $"{Route}/{optionId}"), ("DELETE", $"{Route}/{optionId}") };
        var values = new[] { ("POST", $"{Route}/{optionId}/values"), ("PUT", $"{Route}/{optionId}/values/{valueId}"), ("DELETE", $"{Route}/{optionId}/values/{valueId}") };
        foreach (var (method, path) in options.Concat(values))
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (method is "POST" or "PUT") request.Content = JsonContent.Create(new { nameAr = "حجم", nameEn = "Size", valueAr = "صغير", valueEn = "Small" });
            Assert.Equal(expected, (await _client.SendAsync(request)).StatusCode);
        }

        if (role != "staff")
        {
            foreach (var path in new[] { $"{Route}/manage", $"{Route}/{optionId}/manage", $"{Route}/{optionId}/values/manage", $"{Route}/{optionId}/values/{valueId}/manage" })
                Assert.Equal(expected, (await _client.GetAsync(path)).StatusCode);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task InvalidOptionAndValueNamesAreRejected(string? name)
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(Route, new ProductOptionRequest(name, "Size"))).StatusCode);
        var option = (await (await _client.PostAsJsonAsync(Route, new ProductOptionRequest("الحجم", "Size"))).Content.ReadFromJsonAsync<ProductOptionResponse>())!;
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PutAsJsonAsync($"{Route}/{option.Id}", new ProductOptionRequest("الحجم", name))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync($"{Route}/{option.Id}/values", new ProductOptionValueRequest(name, "Small"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(Route, new ProductOptionRequest(new string('a', 101), "Size"))).StatusCode);
    }
    private void SetRole(string? role) => _client.DefaultRequestHeaders.Authorization = role is null ? null : new AuthenticationHeaderValue("Bearer", _factory.CreateToken(role));
}
