using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using SARE.Application.Common.Security;
using SARE.Application.DTOs.Cart;
using SARE.Application.DTOs.Payments;
using SARE.Domain.Cart;
using SARE.Domain.Catalog;
using SARE.Domain.Enums;
using SARE.Domain.Users;
using SARE.Infrastructure.Persistence;

namespace SARE.Api.Tests;

/// <summary>
/// Black-box cross-stack wire contract tests verifying the exact camelCase JSON shapes,
/// integer enum encodings, .NET Ticks version strings, HubException prefixes, and
/// public /api/v1 + /hubs/cart payloads consumed by <c>frontend/sare_kiosk</c>.
/// </summary>
public sealed class KioskCrossStackContractTests
{
    [Fact]
    public async Task PublicKioskHttpEndpointsEmitExpectedCamelCaseJsonWireShapes()
    {
        await using var factory = new CatalogApiFactory();
        using var client = factory.CreateClient();

        const string cartId = "CART-01";
        const string cartToken = "kiosk-contract-secret";
        const string barcode = "6223000123456";

        await factory.InDatabaseAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            await DbInitializer.SeedDefaultPaymentMethodsAsync(db);

            db.Carts.Add(new Cart
            {
                Id = cartId,
                TokenHash = TokenHasher.HashToken(cartToken),
                Status = CartStatus.Active,
                BatteryPct = 92
            });

            var cat = new Category { Id = Guid.NewGuid(), NameAr = "معلبات", NameEn = "Canned Goods" };
            var prod = new Product
            {
                Id = Guid.NewGuid(),
                CategoryId = cat.Id,
                NameAr = "تونا صن شاين",
                NameEn = "Sunshine Tuna",
                IsActive = true
            };
            var variant = new ProductVariant
            {
                Id = Guid.NewGuid(),
                ProductId = prod.Id,
                Barcode = barcode,
                PriceMinor = 6500,
                WeightG = 180,
                IsActive = true
            };
            db.Categories.Add(cat);
            db.Products.Add(prod);
            db.ProductVariants.Add(variant);
            await db.SaveChangesAsync();
        });

        // 1. GET /health
        var healthResp = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);
        var healthJson = await healthResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("healthy", healthJson.GetProperty("status").GetString());

        // 2. GET /api/v1/variants/by-barcode/{barcode}
        var variantResp = await client.GetAsync($"/api/v1/variants/by-barcode/{barcode}");
        Assert.Equal(HttpStatusCode.OK, variantResp.StatusCode);
        var variantJson = await variantResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(variantJson.TryGetProperty("id", out _));
        Assert.True(variantJson.TryGetProperty("productId", out _));
        Assert.True(variantJson.TryGetProperty("categoryId", out _));
        Assert.Equal("تونا صن شاين", variantJson.GetProperty("productNameAr").GetString());
        Assert.Equal("Sunshine Tuna", variantJson.GetProperty("productNameEn").GetString());
        Assert.Equal(barcode, variantJson.GetProperty("barcode").GetString());
        Assert.Equal(6500, variantJson.GetProperty("priceMinor").GetInt32());
        Assert.Equal(180, variantJson.GetProperty("weightG").GetInt32());

        // 3. GET /api/v1/payment-methods?channel=kiosk
        var methodsResp = await client.GetAsync("/api/v1/payment-methods?channel=kiosk");
        Assert.Equal(HttpStatusCode.OK, methodsResp.StatusCode);
        var methodsJson = await methodsResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("EGP", methodsJson.GetProperty("currency").GetString());
        Assert.Equal(JsonValueKind.Null, methodsJson.GetProperty("walletBalanceMinor").ValueKind);
        var methodsArr = methodsJson.GetProperty("methods");
        Assert.Equal(JsonValueKind.Array, methodsArr.ValueKind);
        Assert.True(methodsArr.GetArrayLength() > 0);
        var firstMethod = methodsArr[0];
        Assert.True(firstMethod.TryGetProperty("code", out _));
        Assert.True(firstMethod.TryGetProperty("providerKey", out _));
        Assert.True(firstMethod.TryGetProperty("nameAr", out _));
        Assert.True(firstMethod.TryGetProperty("nameEn", out _));
        Assert.True(firstMethod.TryGetProperty("sortOrder", out _));
        Assert.True(firstMethod.TryGetProperty("supportsKiosk", out _));
        Assert.True(firstMethod.TryGetProperty("isEligibleForCurrentContext", out _));

        // 4. PATCH /api/v1/carts/{cartId}/telemetry with X-Cart-Token
        using var telemetryReq = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/carts/{cartId}/telemetry")
        {
            Content = JsonContent.Create(new UpdateCartTelemetryRequest(BatteryPct: 85, SwVersion: "1.0.0", Status: CartStatus.Active))
        };
        telemetryReq.Headers.Add("X-Cart-Token", cartToken);
        var telemetryResp = await client.SendAsync(telemetryReq);
        Assert.Equal(HttpStatusCode.OK, telemetryResp.StatusCode);
        var telemetryJson = await telemetryResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(cartId, telemetryJson.GetProperty("cartId").GetString());
        Assert.Equal("active", telemetryJson.GetProperty("status").GetString());
        Assert.Equal(85, telemetryJson.GetProperty("batteryPct").GetInt32());
        Assert.True(telemetryJson.GetProperty("nextReportIntervalSeconds").GetInt32() > 0);
        Assert.True(telemetryJson.TryGetProperty("acknowledgedAt", out _));
    }

    [Fact]
    public async Task CartHubKioskLifecycleAndMockCheckoutEmitExpectedRawWireJsonContracts()
    {
        await using var factory = new CatalogApiFactory();
        using var client = factory.CreateClient();
        const string barcode = "6223000123456";
        var memberId = Guid.NewGuid();

        await factory.InDatabaseAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            await DbInitializer.SeedDefaultPaymentMethodsAsync(db);

            db.Users.Add(new User
            {
                Id = memberId,
                Name = "Omar Khaled",
                Email = "omar.contract@sare.test",
                UserName = "omar.contract@sare.test",
                NfcUid = "NFC-TEST",
                IsActive = true
            });

            var cat = new Category { Id = Guid.NewGuid(), NameAr = "معلبات", NameEn = "Canned Goods" };
            var prod = new Product
            {
                Id = Guid.NewGuid(),
                CategoryId = cat.Id,
                NameAr = "تونا",
                NameEn = "Tuna",
                IsActive = true
            };
            db.Categories.Add(cat);
            db.Products.Add(prod);
            db.ProductVariants.Add(new ProductVariant
            {
                Id = Guid.NewGuid(),
                ProductId = prod.Id,
                Barcode = barcode,
                PriceMinor = 6500,
                WeightG = 180,
                IsActive = true
            });
            await db.SaveChangesAsync();
        });

        // 1. Admin opens CartRegistrationGate, device registers via RegisterCart (raw JsonElement check)
        await using var adminHub = CreateCartHub(factory, UserRoles.Admin);
        await adminHub.StartAsync();
        Assert.True(await adminHub.InvokeAsync<bool>("SetCartRegistrationOpen", true));

        await using var kioskHub = CreateCartHub(factory);
        var sessionUpdates = Channel.CreateUnbounded<JsonElement>();
        var checkoutEvents = Channel.CreateUnbounded<JsonElement>();
        kioskHub.On<JsonElement>("SessionUpdated", payload => sessionUpdates.Writer.TryWrite(payload));
        kioskHub.On<JsonElement>("CheckoutSuccess", payload => checkoutEvents.Writer.TryWrite(payload));
        await kioskHub.StartAsync();

        var regJson = await kioskHub.InvokeAsync<JsonElement>("RegisterCart", new CreateCartRequest("1.0.0"));
        var cartId = regJson.GetProperty("cartId").GetString()!;
        var hardwareToken = regJson.GetProperty("hardwareToken").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(cartId));
        Assert.False(string.IsNullOrWhiteSpace(hardwareToken));
        Assert.Equal("active", regJson.GetProperty("status").GetString());
        Assert.Equal("1.0.0", regJson.GetProperty("swVersion").GetString());

        // Close registration and verify subsequent RegisterCart fails with REGISTRATION_CLOSED: prefix
        Assert.False(await adminHub.InvokeAsync<bool>("SetCartRegistrationOpen", false));
        await using var secondHub = CreateCartHub(factory);
        await secondHub.StartAsync();
        var regClosedEx = await Assert.ThrowsAsync<HubException>(() =>
            secondHub.InvokeAsync<JsonElement>("RegisterCart", new CreateCartRequest("1.0.0")));
        Assert.Contains("REGISTRATION_CLOSED:", regClosedEx.Message);

        // 2. JoinCartGroup + StartSession
        var joinResult = await kioskHub.InvokeAsync<JsonElement?>("JoinCartGroup", cartId, hardwareToken);
        Assert.True(joinResult is null || joinResult.Value.ValueKind == JsonValueKind.Null);

        var startJson = await kioskHub.InvokeAsync<JsonElement>("StartSession", new CartStartSessionRequest());
        var sessionId = startJson.GetProperty("sessionId").GetGuid();
        Assert.Equal(cartId, startJson.GetProperty("cartId").GetString());
        Assert.Equal("open", startJson.GetProperty("status").GetString());
        var startVersion = startJson.GetProperty("version").GetString()!;
        Assert.True(long.TryParse(startVersion, out var startTicks) && startTicks > 600_000_000_000_000_000L);
        Assert.Equal(0, startJson.GetProperty("basketState").GetInt32()); // Verified = 0

        // 3. ReportCartMovement (Scan + Enter with cumulative BasketWeightDto)
        var bootId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var moveJson = await kioskHub.InvokeAsync<JsonElement>("ReportCartMovement", sessionId,
            new CartMovementRequest(
                Guid.NewGuid(),
                Guid.NewGuid(),
                1,
                bootId,
                now,
                now,
                [
                    new(CartItemAction.Scan, barcode, CartItemSource.Scanner),
                    new(CartItemAction.Enter, barcode, CartItemSource.Scanner)
                ],
                new BasketWeightDto(0, 180, true)));

        Assert.Equal(2, moveJson.GetProperty("nextSequence").GetInt32());
        var moveSession = moveJson.GetProperty("session");
        Assert.Equal(6500, moveSession.GetProperty("totalMinor").GetInt32());
        Assert.Equal(180, moveSession.GetProperty("basketWeightG").GetInt32());
        Assert.Equal(180, moveSession.GetProperty("expectedBasketWeightG").GetInt32());
        Assert.Equal(0, moveSession.GetProperty("basketState").GetInt32()); // Verified
        Assert.True(moveSession.GetProperty("canCheckout").GetBoolean());

        var item0 = moveSession.GetProperty("items")[0];
        var itemId = item0.GetProperty("id").GetGuid();
        Assert.Equal(1, item0.GetProperty("source").GetInt32()); // Scanner = 1
        Assert.Equal(1, item0.GetProperty("basketPresence").GetInt32()); // Inside = 1
        Assert.Equal(180, item0.GetProperty("expectedWeightG").GetInt32());
        Assert.Equal(JsonValueKind.Null, item0.GetProperty("removalRequestedAt").ValueKind);

        // 4. CreateSessionClaimCode (on guest session), then AttachCustomer
        var claimJson = await kioskHub.InvokeAsync<JsonElement>("CreateSessionClaimCode", sessionId);
        Assert.Equal(sessionId, claimJson.GetProperty("sessionId").GetGuid());
        Assert.Equal(cartId, claimJson.GetProperty("cartId").GetString());
        Assert.False(string.IsNullOrWhiteSpace(claimJson.GetProperty("claimCode").GetString()));
        Assert.True(claimJson.TryGetProperty("expiresAtUtc", out _));

        var attachedJson = await kioskHub.InvokeAsync<JsonElement>("AttachCustomer", sessionId, "NFC-TEST");
        Assert.Equal("Omar Khaled", attachedJson.GetProperty("userName").GetString());
        Assert.Equal(memberId, attachedJson.GetProperty("userId").GetGuid());

        // 5. RemoveSessionItem -> CancelItemRemoval preserves item and restores canCheckout
        var removedJson = await kioskHub.InvokeAsync<JsonElement>("RemoveSessionItem", sessionId, itemId);
        Assert.False(removedJson.GetProperty("canCheckout").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, removedJson.GetProperty("items")[0].GetProperty("removalRequestedAt").ValueKind);

        var restoredJson = await kioskHub.InvokeAsync<JsonElement>("CancelItemRemoval", sessionId, itemId);
        Assert.True(restoredJson.GetProperty("canCheckout").GetBoolean());
        Assert.Equal(JsonValueKind.Null, restoredJson.GetProperty("items")[0].GetProperty("removalRequestedAt").ValueKind);

        // 6. GetPaymentMethods -> InitiatePayment("mock_qr") -> POST /api/v1/payments/mock/{id}/complete
        var hubMethodsJson = await kioskHub.InvokeAsync<JsonElement>("GetPaymentMethods", sessionId);
        Assert.Equal("EGP", hubMethodsJson.GetProperty("currency").GetString());

        var initJson = await kioskHub.InvokeAsync<JsonElement>("InitiatePayment", sessionId,
            new InitiatePaymentRequest("mock_qr", "contract-qr-1"));
        var paymentEl = initJson.GetProperty("payment");
        var paymentId = paymentEl.GetProperty("id").GetGuid();
        Assert.Equal(0, paymentEl.GetProperty("purpose").GetInt32()); // SessionCheckout = 0
        Assert.Equal(0, paymentEl.GetProperty("status").GetInt32()); // Pending = 0
        Assert.Equal(1, paymentEl.GetProperty("actionType").GetInt32()); // QrUrl = 1
        Assert.False(string.IsNullOrWhiteSpace(paymentEl.GetProperty("actionPayload").GetString()));
        Assert.Equal(paymentId, initJson.GetProperty("session").GetProperty("activePayment").GetProperty("paymentId").GetGuid());

        // Drain earlier CheckoutSuccess queue (none yet), then trigger mock complete endpoint
        while (checkoutEvents.Reader.TryRead(out _)) { }
        var mockResp = await client.PostAsJsonAsync($"/api/v1/payments/mock/{paymentId}/complete", new StaffPaymentDecisionRequest("Contract test"));
        Assert.Equal(HttpStatusCode.OK, mockResp.StatusCode);
        var mockTxJson = await mockResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, mockTxJson.GetProperty("status").GetInt32()); // Succeeded = 1

        // 7. Verify CheckoutSuccess & SessionUpdated(closed, paid) wire payloads pushed to cart group
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var checkoutJson = await checkoutEvents.Reader.ReadAsync(cts.Token);
        Assert.Equal(cartId, checkoutJson.GetProperty("cartId").GetString());
        Assert.Equal(sessionId, checkoutJson.GetProperty("sessionId").GetGuid());
        Assert.Equal(6500, checkoutJson.GetProperty("totalPaidMinor").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(checkoutJson.GetProperty("receiptHash").GetString()));
        Assert.True(checkoutJson.TryGetProperty("timestamp", out _));

        JsonElement? closedSessionJson = null;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && closedSessionJson is null)
        {
            while (sessionUpdates.Reader.TryRead(out var update))
            {
                if (update.GetProperty("status").GetString() == "closed")
                {
                    closedSessionJson = update;
                }
            }
            if (closedSessionJson is null) await Task.Delay(25);
        }

        Assert.NotNull(closedSessionJson);
        Assert.Equal("paid", closedSessionJson.Value.GetProperty("closeReason").GetString());
        Assert.False(closedSessionJson.Value.GetProperty("canCheckout").GetBoolean());
    }

    [Fact]
    public async Task ScanOnlyMovementWithoutScaleLeavesItemUnconfirmedAndAllowCheckoutWithoutScaleWeight()
    {
        await using var factory = new CatalogApiFactory();
        using var client = factory.CreateClient();
        const string cartId = "NO-SCALE-CART";
        const string token = "no-scale-secret";
        const string barcode = "6223000654321";

        await factory.InDatabaseAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            db.Carts.Add(new Cart { Id = cartId, TokenHash = TokenHasher.HashToken(token) });
            var cat = new Category { Id = Guid.NewGuid(), NameAr = "مشروبات", NameEn = "Beverages" };
            var prod = new Product { Id = Guid.NewGuid(), CategoryId = cat.Id, NameAr = "عصير", NameEn = "Juice" };
            db.Categories.Add(cat);
            db.Products.Add(prod);
            db.ProductVariants.Add(new ProductVariant { Id = Guid.NewGuid(), ProductId = prod.Id, Barcode = barcode, PriceMinor = 4500, WeightG = 1050 });
            await db.SaveChangesAsync();
        });

        await using var hub = CreateCartHub(factory);
        await hub.StartAsync();
        await hub.InvokeAsync<JsonElement?>("JoinCartGroup", cartId, token);
        var start = await hub.InvokeAsync<JsonElement>("StartSession", new CartStartSessionRequest());
        var sessionId = start.GetProperty("sessionId").GetGuid();

        var now = DateTime.UtcNow;
        var moveJson = await hub.InvokeAsync<JsonElement>("ReportCartMovement", sessionId,
            new CartMovementRequest(
                Guid.NewGuid(),
                Guid.NewGuid(),
                1,
                Guid.NewGuid(),
                now,
                now,
                [new(CartItemAction.Scan, barcode, CartItemSource.Scanner)],
                Weight: null));

        var session = moveJson.GetProperty("session");
        var item = session.GetProperty("items")[0];
        Assert.Equal(0, item.GetProperty("basketPresence").GetInt32()); // Unconfirmed = 0
        Assert.Equal(1050, item.GetProperty("expectedWeightG").GetInt32());
        Assert.Equal(JsonValueKind.Null, session.GetProperty("basketWeightG").ValueKind);
        Assert.Equal(0, session.GetProperty("expectedBasketWeightG").GetInt64());
        Assert.True(session.GetProperty("canCheckout").GetBoolean());
    }

    private static HubConnection CreateCartHub(CatalogApiFactory factory, string? role = null) =>
        new HubConnectionBuilder()
            .WithUrl("http://localhost/hubs/cart", options =>
            {
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
                if (role is not null)
                    options.AccessTokenProvider = () => Task.FromResult<string?>(factory.CreateToken(role));
            })
            .Build();
}
