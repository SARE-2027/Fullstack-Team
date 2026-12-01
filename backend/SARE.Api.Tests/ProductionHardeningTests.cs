using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SARE.Application.DTOs.Auth;

namespace SARE.Api.Tests;

public sealed class ProductionHardeningTests
{
    [Fact]
    public async Task HealthEndpointVerifiesDatabaseConnectivity()
    {
        await using var factory = new CatalogApiFactory();
        await factory.InDatabaseAsync(db => db.Database.EnsureCreatedAsync());
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("healthy", body.GetProperty("status").GetString());
        Assert.Equal("connected", body.GetProperty("database").GetString());
    }

    [Fact]
    public async Task AuthEndpointsEnforceRateLimitWhenConfigured()
    {
        await using var factory = new CatalogApiFactory
        {
            UseApplicationJwt = true,
            AuthRateLimitPerMinute = 2
        };
        await factory.InDatabaseAsync(db => db.Database.EnsureCreatedAsync());
        using var client = factory.CreateClient();

        var loginReq = new LoginRequest("nobody@example.com", "Password123!");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/v1/auth/login", loginReq)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/v1/auth/login", loginReq)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.PostAsJsonAsync("/api/v1/auth/login", loginReq)).StatusCode);
    }

    [Fact]
    public async Task ConfiguredCorsAllowsListedOriginsAndBlocksUnlistedOrigins()
    {
        await using var factory = new CatalogApiFactory
        {
            CorsAllowedOrigins = ["https://admin.sare.app"]
        };
        await factory.InDatabaseAsync(db => db.Database.EnsureCreatedAsync());
        using var client = factory.CreateClient();

        using var allowedReq = new HttpRequestMessage(HttpMethod.Get, "/health");
        allowedReq.Headers.Add("Origin", "https://admin.sare.app");
        var allowedResp = await client.SendAsync(allowedReq);
        Assert.Equal(HttpStatusCode.OK, allowedResp.StatusCode);
        Assert.Equal("https://admin.sare.app", allowedResp.Headers.GetValues("Access-Control-Allow-Origin").Single());

        using var blockedReq = new HttpRequestMessage(HttpMethod.Get, "/health");
        blockedReq.Headers.Add("Origin", "https://evil.example");
        var blockedResp = await client.SendAsync(blockedReq);
        Assert.Equal(HttpStatusCode.OK, blockedResp.StatusCode);
        Assert.False(blockedResp.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task ProductionStartupRejectsDefaultDevSecrets()
    {
        await using var factory = new CatalogApiFactory
        {
            EnvironmentName = "Production"
        };

        var ex = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Contains("Jwt:SecretKey", ex.Message);
    }
}
