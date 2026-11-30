using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using SARE.Application.DTOs.Payments;
using SARE.Domain.Users;
using SARE.Infrastructure.Persistence;

namespace SARE.Api.Tests;

public sealed class PaymentMethodsAdminTests : IAsyncLifetime
{
    private readonly CatalogApiFactory _factory = new();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient();
        await _factory.InDatabaseAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            await DbInitializer.SeedDefaultPaymentMethodsAsync(db);
        });
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task PublicEndpointsListEnabledMethodsAndFilterByChannel()
    {
        var kiosk = await _client.GetFromJsonAsync<AvailablePaymentMethodsResponse>("/api/v1/payment-methods?channel=kiosk");
        Assert.NotNull(kiosk);
        Assert.Equal("EGP", kiosk.Currency);
        Assert.Equal(7, kiosk.Methods.Count);
        Assert.Contains(kiosk.Methods, m => m.Code == "vodafone_cash" && m.SupportsTransferProof);
        Assert.Contains(kiosk.Methods, m => m.Code == "instapay" && m.SupportsTransferProof);
        Assert.Contains(kiosk.Methods, m => m.Code == "wallet" && m.RequiresAuthenticatedUser);

        var topup = await _client.GetFromJsonAsync<AvailablePaymentMethodsResponse>("/api/v1/payment-methods?channel=topup");
        Assert.NotNull(topup);
        Assert.DoesNotContain(topup.Methods, m => m.Code == "wallet");
        Assert.Contains(topup.Methods, m => m.Code == "instapay");
        Assert.Contains(topup.Methods, m => m.Code == "vodafone_cash");
        Assert.Contains(topup.Methods, m => m.Code == "cash");
    }

    [Fact]
    public async Task AdminCanCreateUpdateAndTogglePaymentMethodsWithoutRestart()
    {
        // Unauthenticated -> 401
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/v1/admin/payment-methods")).StatusCode);

        // Staff / Customer -> 403
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken(UserRoles.Staff));
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.GetAsync("/api/v1/admin/payment-methods")).StatusCode);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken(UserRoles.Customer));
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.GetAsync("/api/v1/admin/payment-methods")).StatusCode);

        // Admin access
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken(UserRoles.Admin));

        // Unknown provider rejected (BusinessRuleException -> 400 BadRequest)
        var badProvider = await _client.PostAsJsonAsync("/api/v1/admin/payment-methods", new CreatePaymentMethodRequest(
            Code: "fawry_test",
            ProviderKey: "unregistered_provider",
            NameAr: "فوري",
            NameEn: "Fawry"));
        Assert.Equal(HttpStatusCode.BadRequest, badProvider.StatusCode);

        // Create second InstaPay branch method reusing the pluggable instapay provider
        var createdResponse = await _client.PostAsJsonAsync("/api/v1/admin/payment-methods", new CreatePaymentMethodRequest(
            Code: "instapay_vip",
            ProviderKey: "instapay",
            NameAr: "إنستا باي VIP",
            NameEn: "InstaPay VIP",
            SortOrder: 25,
            MinAmountMinor: 5000,
            MaxAmountMinor: 1_000_000,
            SupportsWalletTopUp: true,
            SettingsJson: "{\"ipa\":\"vip.sare@instapay\",\"merchantName\":\"SARE VIP\"}"));
        Assert.Equal(HttpStatusCode.Created, createdResponse.StatusCode);
        var created = await createdResponse.Content.ReadFromJsonAsync<PaymentMethodAdminResponse>();
        Assert.NotNull(created);
        Assert.Equal("instapay_vip", created.Code);
        Assert.True(created.HandlerRegistered);
        Assert.True(created.HandlerAvailable);

        // Duplicate code -> 409
        var duplicate = await _client.PostAsJsonAsync("/api/v1/admin/payment-methods", new CreatePaymentMethodRequest(
            Code: "instapay_vip", ProviderKey: "instapay", NameAr: "مكرر", NameEn: "Dup"));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        // Update Vodafone Cash phone live
        var updateResponse = await _client.PutAsJsonAsync("/api/v1/admin/payment-methods/vodafone_cash", new UpdatePaymentMethodRequest(
            NameAr: "فودافون كاش المحدث",
            NameEn: "Vodafone Cash Updated",
            DescriptionAr: "تحويل فوري",
            DescriptionEn: "Instant transfer",
            IconKey: "vodafone_cash",
            IsEnabled: true,
            SortOrder: 15,
            RequiresAuthenticatedUser: false,
            SupportsKiosk: true,
            SupportsMobile: true,
            SupportsWalletTopUp: true,
            MinAmountMinor: 100,
            MaxAmountMinor: 500_000,
            ExpiresInSeconds: 600,
            SettingsJson: "{\"merchantPhone\":\"01099887766\",\"merchantName\":\"SARE Branch 1\"}"));
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
        var updated = await updateResponse.Content.ReadFromJsonAsync<PaymentMethodAdminResponse>();
        Assert.Contains("01099887766", updated!.SettingsJson!);

        // Disable via PATCH -> disappears immediately from public list
        var disableResponse = await _client.PatchAsJsonAsync("/api/v1/admin/payment-methods/instapay_vip/status",
            new UpdatePaymentMethodStatusRequest(false));
        Assert.Equal(HttpStatusCode.OK, disableResponse.StatusCode);

        var publicAfter = await _client.GetFromJsonAsync<AvailablePaymentMethodsResponse>("/api/v1/payment-methods");
        Assert.DoesNotContain(publicAfter!.Methods, m => m.Code == "instapay_vip");
    }

    [Fact]
    public async Task DisablingMockProviderInProductionHidesMockMethodsAndBlocksSimulation()
    {
        await using var prodFactory = new CatalogApiFactory { EnableMockProvider = false };
        using var prodClient = prodFactory.CreateClient();
        await prodFactory.InDatabaseAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            await DbInitializer.SeedDefaultPaymentMethodsAsync(db);
        });

        var methods = await prodClient.GetFromJsonAsync<AvailablePaymentMethodsResponse>("/api/v1/payment-methods");
        Assert.NotNull(methods);
        Assert.DoesNotContain(methods.Methods, m => m.ProviderKey == "mock");
        Assert.Equal(5, methods.Methods.Count);

        var simResponse = await prodClient.PostAsJsonAsync($"/api/v1/payments/mock/{Guid.NewGuid()}/complete", new StaffPaymentDecisionRequest());
        Assert.Equal(HttpStatusCode.Forbidden, simResponse.StatusCode);
    }
}
