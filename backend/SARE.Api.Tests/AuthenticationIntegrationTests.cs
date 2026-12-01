using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SARE.Application.Common.Security;
using SARE.Application.DTOs.Auth;
using SARE.Application.DTOs.Catalog;
using SARE.Domain.Users;

namespace SARE.Api.Tests;

public sealed class AuthenticationIntegrationTests : IAsyncLifetime
{
    private readonly CatalogApiFactory _factory = new() { UseApplicationJwt = true };
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient();
        await _factory.InDatabaseAsync(db => db.Database.EnsureCreatedAsync());
        await using var scope = _factory.Services.CreateAsyncScope();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<Role>>();
        foreach (var role in UserRoles.All) Assert.True((await roles.CreateAsync(new Role(role))).Succeeded);
    }
    public async Task DisposeAsync() { _client.Dispose(); await _factory.DisposeAsync(); }

    [Fact]
    public async Task RegistrationLoginNfcRefreshAndRevokeWorkThroughTheCombinedPipeline()
    {
        var registration = await _client.PostAsJsonAsync("/api/v1/auth/register", new RegisterRequest("Customer", "customer@example.com", "Password123!", "NFC-123"));
        Assert.Equal(HttpStatusCode.OK, registration.StatusCode);
        var auth = (await registration.Content.ReadFromJsonAsync<AuthResponse>())!;
        Assert.Contains(UserRoles.Customer, auth.Roles);
        SetToken(auth.AccessToken);
        Assert.Equal(auth.Id, (await _client.GetFromJsonAsync<UserDto>("/api/v1/auth/me"))!.Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.GetAsync("/api/v1/categories/manage")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.PostAsJsonAsync("/api/v1/products", new ProductRequest(Guid.NewGuid(), "Name", "Name", null))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest("customer@example.com", "wrong"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsJsonAsync("/api/v1/auth/login-nfc", new NfcLoginRequest("NFC-123"))).StatusCode);
        var refresh = await _client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshTokenRequest(auth.AccessToken, auth.RefreshToken));
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
        var next = (await refresh.Content.ReadFromJsonAsync<AuthResponse>())!;
        Assert.NotEqual(auth.RefreshToken, next.RefreshToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshTokenRequest(auth.AccessToken, auth.RefreshToken))).StatusCode);
        var otherReg = await _client.PostAsJsonAsync("/api/v1/auth/register", new RegisterRequest("Other", "other@example.com", "Password123!"));
        var otherAuth = (await otherReg.Content.ReadFromJsonAsync<AuthResponse>())!;
        SetToken(otherAuth.AccessToken);
        // Another authenticated user cannot revoke someone else's refresh token.
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PostAsJsonAsync("/api/v1/auth/revoke", next.RefreshToken)).StatusCode);
        var stillValid = await _client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshTokenRequest(next.AccessToken, next.RefreshToken));
        Assert.Equal(HttpStatusCode.OK, stillValid.StatusCode);
        var latest = (await stillValid.Content.ReadFromJsonAsync<AuthResponse>())!;

        SetToken(latest.AccessToken);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PostAsJsonAsync("/api/v1/auth/revoke", latest.RefreshToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshTokenRequest(latest.AccessToken, latest.RefreshToken))).StatusCode);
    }

    [Theory]
    [InlineData(UserRoles.Admin, HttpStatusCode.Created)]
    [InlineData(UserRoles.Staff, HttpStatusCode.Forbidden)]
    public async Task IdentityRoleTokensCanAccessTheCorrectCatalogRoutes(string role, HttpStatusCode createStatus)
    {
        var auth = await CreateRoleUserAsync(role);
        SetToken(auth.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/v1/products/manage")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/v1/dashboard/summary")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/v1/categories/manage")).StatusCode);
        Assert.Equal(createStatus,
            (await _client.PostAsJsonAsync("/api/v1/categories", new CategoryRequest("مشروبات", "Drinks"))).StatusCode);
    }

    [Fact]
    public async Task RefreshTokensAreStoredHashedAndMalformedAccessTokensReturnUnauthorized()
    {
        var registration = await _client.PostAsJsonAsync("/api/v1/auth/register",
            new RegisterRequest("Hash Check", "hash@example.com", "Password123!"));
        Assert.Equal(HttpStatusCode.OK, registration.StatusCode);
        var auth = (await registration.Content.ReadFromJsonAsync<AuthResponse>())!;

        // Verify raw refresh token is NEVER stored plaintext; only its SHA-256 hash exists in DB
        await _factory.InDatabaseAsync(async db =>
        {
            var stored = await db.RefreshTokens.SingleAsync(t => t.UserId == auth.Id);
            Assert.NotEqual(auth.RefreshToken, stored.Token);
            Assert.Equal(TokenHasher.HashToken(auth.RefreshToken), stored.Token);
        });

        // Malformed / tampered JWTs must return 401 Unauthorized, never 500
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshTokenRequest("not-a-jwt", auth.RefreshToken))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshTokenRequest(auth.AccessToken + "tampered", auth.RefreshToken))).StatusCode);
    }

    [Fact]
    public async Task RefreshTokenRotationAtomicallyRevokesUsedAndRejectsExpiredTokens()
    {
        var registration = await _client.PostAsJsonAsync("/api/v1/auth/register",
            new RegisterRequest("Rotate User", "rotate@example.com", "Password123!"));
        var auth = (await registration.Content.ReadFromJsonAsync<AuthResponse>())!;
        var originalHash = TokenHasher.HashToken(auth.RefreshToken);

        // First refresh succeeds and marks the original hashed token revoked
        var first = await _client.PostAsJsonAsync("/api/v1/auth/refresh",
            new RefreshTokenRequest(auth.AccessToken, auth.RefreshToken));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var rotated = (await first.Content.ReadFromJsonAsync<AuthResponse>())!;

        await _factory.InDatabaseAsync(async db =>
        {
            var oldRow = await db.RefreshTokens.SingleAsync(t => t.Token == originalHash);
            Assert.NotNull(oldRow.RevokedAtUtc);
            Assert.Equal(2, await db.RefreshTokens.CountAsync(t => t.UserId == auth.Id));
        });

        // Replaying the revoked refresh token fails with 401 and creates no new row
        var replay = await _client.PostAsJsonAsync("/api/v1/auth/refresh",
            new RefreshTokenRequest(auth.AccessToken, auth.RefreshToken));
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);

        // An expired refresh token is rejected with 401 without issuing a new token
        var rotatedHash = TokenHasher.HashToken(rotated.RefreshToken);
        await _factory.InDatabaseAsync(async db =>
        {
            var row = await db.RefreshTokens.SingleAsync(t => t.Token == rotatedHash);
            row.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        });

        var expired = await _client.PostAsJsonAsync("/api/v1/auth/refresh",
            new RefreshTokenRequest(rotated.AccessToken, rotated.RefreshToken));
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);

        await _factory.InDatabaseAsync(async db =>
            Assert.Equal(2, await db.RefreshTokens.CountAsync(t => t.UserId == auth.Id)));
    }

    [Fact]
    public async Task NfcRegistrationTrimsBeforeDuplicateCheckAndNfcLoginBlocksPrivilegedRoles()
    {
        var first = await _client.PostAsJsonAsync("/api/v1/auth/register",
            new RegisterRequest("First", "nfc1@example.com", "Password123!", "NFC-TRIM-1"));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        // Padded duplicate NFC UID must return 400 BadRequest (not 500 from DB unique constraint)
        var paddedDuplicate = await _client.PostAsJsonAsync("/api/v1/auth/register",
            new RegisterRequest("Second", "nfc2@example.com", "Password123!", "  NFC-TRIM-1  "));
        Assert.Equal(HttpStatusCode.BadRequest, paddedDuplicate.StatusCode);

        // Elevate user to Staff -> NFC login must be rejected
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
            var user = (await users.FindByEmailAsync("nfc1@example.com"))!;
            Assert.True((await users.AddToRoleAsync(user, UserRoles.Staff)).Succeeded);
        }

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.PostAsJsonAsync("/api/v1/auth/login-nfc", new NfcLoginRequest("NFC-TRIM-1"))).StatusCode);
    }

    [Fact]
    public async Task RepeatedFailedLoginsTriggerAccountLockout()
    {
        var reg = await _client.PostAsJsonAsync("/api/v1/auth/register",
            new RegisterRequest("Lockout User", "lockout@example.com", "Password123!", "NFC-LOCK-1"));
        Assert.Equal(HttpStatusCode.OK, reg.StatusCode);

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await _client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest("lockout@example.com", "WrongPass!"))).StatusCode);
        }

        // 6th attempt with the CORRECT password is still rejected while locked out
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest("lockout@example.com", "Password123!"))).StatusCode);

        // NFC login also respects account lockout
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.PostAsJsonAsync("/api/v1/auth/login-nfc", new NfcLoginRequest("NFC-LOCK-1"))).StatusCode);
    }

    [Fact]
    public async Task AuthErrorsReturnRfc7807ProblemDetails()
    {
        // Validation error -> 400 application/problem+json with camelCase errors dictionary
        var invalidRequest = await _client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest("", ""));
        Assert.Equal(HttpStatusCode.BadRequest, invalidRequest.StatusCode);
        Assert.Equal("application/problem+json", invalidRequest.Content.Headers.ContentType?.MediaType);
        using (var doc = JsonDocument.Parse(await invalidRequest.Content.ReadAsStringAsync()))
        {
            Assert.Equal(400, doc.RootElement.GetProperty("status").GetInt32());
            Assert.True(doc.RootElement.TryGetProperty("errors", out var errors));
            Assert.True(errors.TryGetProperty("email", out _));
            Assert.True(doc.RootElement.TryGetProperty("traceId", out _));
        }

        // Invalid credentials -> 401 application/problem+json with errorCode & detail
        var unauthorized = await _client.PostAsJsonAsync("/api/v1/auth/login",
            new LoginRequest("nobody@example.com", "Password123!"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        Assert.Equal("application/problem+json", unauthorized.Content.Headers.ContentType?.MediaType);
        using (var doc = JsonDocument.Parse(await unauthorized.Content.ReadAsStringAsync()))
        {
            Assert.Equal(401, doc.RootElement.GetProperty("status").GetInt32());
            Assert.Equal("INVALID_CREDENTIALS", doc.RootElement.GetProperty("errorCode").GetString());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("detail").GetString()));
            Assert.True(doc.RootElement.TryGetProperty("traceId", out _));
        }

        // Duplicate registration -> 400 application/problem+json with EMAIL_ALREADY_EXISTS
        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsJsonAsync("/api/v1/auth/register",
                new RegisterRequest("Dup", "dup@example.com", "Password123!"))).StatusCode);
        var duplicate = await _client.PostAsJsonAsync("/api/v1/auth/register",
            new RegisterRequest("Dup 2", "dup@example.com", "Password123!"));
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        Assert.Equal("application/problem+json", duplicate.Content.Headers.ContentType?.MediaType);
        using (var doc = JsonDocument.Parse(await duplicate.Content.ReadAsStringAsync()))
        {
            Assert.Equal(400, doc.RootElement.GetProperty("status").GetInt32());
            Assert.Equal("EMAIL_ALREADY_EXISTS", doc.RootElement.GetProperty("errorCode").GetString());
            Assert.True(doc.RootElement.TryGetProperty("traceId", out _));
        }
    }


    private async Task<AuthResponse> CreateRoleUserAsync(string role)
    {
        await _client.PostAsJsonAsync("/api/v1/auth/register", new RegisterRequest("Team", "team@example.com", "Password123!"));
        await using var scope = _factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var user = (await users.FindByEmailAsync("team@example.com"))!;
        Assert.True((await users.AddToRoleAsync(user, role)).Succeeded);
        var response = await _client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest("team@example.com", "Password123!"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }
    private void SetToken(string token) => _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
}
