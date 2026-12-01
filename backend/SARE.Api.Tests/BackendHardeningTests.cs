using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SARE.Api.Extensions;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Application.Common.Security;
using SARE.Application.DTOs.Auth;
using SARE.Application.DTOs.Cart;
using SARE.Application.DTOs.Payments;
using SARE.Domain.Cart;
using SARE.Domain.Catalog;
using SARE.Domain.Enums;
using SARE.Domain.Users;
using SARE.Infrastructure.Persistence;

namespace SARE.Api.Tests;

public sealed class BackendHardeningTests
{
    [Fact]
    public async Task TelemetryEndpointRequiresProvisionedTokenAndDoesNotEnumerateCarts()
    {
        await using var factory = new CatalogApiFactory();
        using var client = factory.CreateClient();
        await factory.InDatabaseAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            db.Carts.Add(new Cart { Id = "UNPROV-CART", TokenHash = string.Empty, BatteryPct = 90 });
            db.Carts.Add(new Cart { Id = "PROV-CART", TokenHash = TokenHasher.HashToken("valid-secret"), BatteryPct = 90 });
            await db.SaveChangesAsync();
        });

        // 1. Missing cart returns 401 INVALID_CART_TOKEN (NOT 404).
        using var missingReq = new HttpRequestMessage(HttpMethod.Patch, "/api/v1/carts/NON-EXISTENT/telemetry")
        {
            Content = JsonContent.Create(new UpdateCartTelemetryRequest(BatteryPct: 50, SwVersion: null))
        };
        missingReq.Headers.Add("X-Cart-Token", "any-token");
        var missingResp = await client.SendAsync(missingReq);
        Assert.Equal(HttpStatusCode.Unauthorized, missingResp.StatusCode);
        var missingJson = await missingResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("INVALID_CART_TOKEN", missingJson.GetProperty("errorCode").GetString());

        // 2. Unprovisioned cart (empty TokenHash) returns 401 INVALID_CART_TOKEN even with or without header.
        using var unprovReq = new HttpRequestMessage(HttpMethod.Patch, "/api/v1/carts/UNPROV-CART/telemetry")
        {
            Content = JsonContent.Create(new UpdateCartTelemetryRequest(BatteryPct: null, SwVersion: null, Status: CartStatus.Disabled))
        };
        unprovReq.Headers.Add("X-Cart-Token", "attempt");
        var unprovResp = await client.SendAsync(unprovReq);
        Assert.Equal(HttpStatusCode.Unauthorized, unprovResp.StatusCode);
        Assert.Equal("INVALID_CART_TOKEN", (await unprovResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());

        // 3. Wrong token returns 401 INVALID_CART_TOKEN.
        using var wrongReq = new HttpRequestMessage(HttpMethod.Patch, "/api/v1/carts/PROV-CART/telemetry")
        {
            Content = JsonContent.Create(new UpdateCartTelemetryRequest(BatteryPct: 40, SwVersion: null))
        };
        wrongReq.Headers.Add("X-Cart-Token", "wrong-secret");
        var wrongResp = await client.SendAsync(wrongReq);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongResp.StatusCode);

        // 4. Valid token succeeds.
        using var validReq = new HttpRequestMessage(HttpMethod.Patch, "/api/v1/carts/PROV-CART/telemetry")
        {
            Content = JsonContent.Create(new UpdateCartTelemetryRequest(BatteryPct: 77, SwVersion: "1.2.3"))
        };
        validReq.Headers.Add("X-Cart-Token", "valid-secret");
        var validResp = await client.SendAsync(validReq);
        Assert.Equal(HttpStatusCode.OK, validResp.StatusCode);
        var body = await validResp.Content.ReadFromJsonAsync<CartTelemetryResponse>();
        Assert.Equal((short)77, body!.BatteryPct);
    }

    [Fact]
    public async Task CartHubJoinIsUniformGuardsLeaveStoresVerifiedHashAndPreventsDuplicateGroupEvents()
    {
        await using var factory = new CatalogApiFactory();
        using var client = factory.CreateClient();
        const string cartId = "HUB-HARDEN-1";
        const string token = "hub-harden-secret";
        await factory.InDatabaseAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            db.Carts.Add(new Cart { Id = cartId, TokenHash = TokenHasher.HashToken(token), BatteryPct = 95 });
            db.Carts.Add(new Cart { Id = "NULL-HASH-CART", TokenHash = string.Empty });
            await db.SaveChangesAsync();
        });

        await using var hub = CreateCartHub(factory);
        await hub.StartAsync();

        // Missing cart, null-hash cart, and wrong token all return INVALID_CART_TOKEN.
        var missingErr = await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", "DOES-NOT-EXIST", token));
        Assert.Contains("INVALID_CART_TOKEN:", missingErr.Message);
        var nullHashErr = await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", "NULL-HASH-CART", "anything"));
        Assert.Contains("INVALID_CART_TOKEN:", nullHashErr.Message);
        var wrongTokenErr = await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", cartId, "bad"));
        Assert.Contains("INVALID_CART_TOKEN:", wrongTokenErr.Message);

        // LeaveCartGroup ignores whitespace without throwing.
        await hub.InvokeAsync("LeaveCartGroup", "   ");

        // Staff joining JoinCartGroup BEFORE JoinSessionsGroup must NOT receive duplicate events.
        await using var staffBeforeHub = CreateCartHub(factory, UserRoles.Staff);
        var beforeSessionEvents = new ConcurrentQueue<CartSummaryResponse>();
        var beforeCartEvents = new ConcurrentQueue<CartFleetItemResponse>();
        staffBeforeHub.On<CartSummaryResponse>("SessionUpdated", s => beforeSessionEvents.Enqueue(s));
        staffBeforeHub.On<CartFleetItemResponse>("CartUpdated", c => beforeCartEvents.Enqueue(c));
        await staffBeforeHub.StartAsync();

        await staffBeforeHub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", cartId, token);
        await staffBeforeHub.InvokeAsync("JoinSessionsGroup");

        // Trigger SessionUpdated + CartUpdated via telemetry & StartSession
        await staffBeforeHub.InvokeAsync<CartTelemetryResponse>("UpdateCartTelemetry", new UpdateCartTelemetryRequest(BatteryPct: 88, SwVersion: null));
        var started = await staffBeforeHub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());

        await WaitUntilAsync(() => beforeSessionEvents.Count >= 1 && beforeCartEvents.Count >= 2);
        await Task.Delay(100);
        Assert.Single(beforeSessionEvents);
        Assert.Equal(started.SessionId, beforeSessionEvents.First().SessionId);
        Assert.Equal(2, beforeCartEvents.Count); // 1 from UpdateCartTelemetry, 1 from StartSession (no duplicates!)

        // Leaving sessions group restores cart-level subscription while still joined to cart.
        await staffBeforeHub.InvokeAsync("LeaveSessionsGroup");
        await staffBeforeHub.InvokeAsync<CartTelemetryResponse>("UpdateCartTelemetry", new UpdateCartTelemetryRequest(BatteryPct: 87, SwVersion: null));
        await WaitUntilAsync(() => beforeCartEvents.Count >= 3);
        await Task.Delay(100);
        Assert.Equal(3, beforeCartEvents.Count);

        // Rotating TokenHash invalidates telemetry on existing connection via VerifiedTokenHash check.
        await factory.InDatabaseAsync(async db =>
        {
            var c = await db.Carts.SingleAsync(x => x.Id == cartId);
            c.TokenHash = TokenHasher.HashToken("rotated-token");
            await db.SaveChangesAsync();
        });
        var telemetryErr = await Assert.ThrowsAsync<HubException>(() =>
            staffBeforeHub.InvokeAsync<CartTelemetryResponse>("UpdateCartTelemetry", new UpdateCartTelemetryRequest(BatteryPct: 86, SwVersion: null)));
        Assert.Contains("INVALID_CART_TOKEN", telemetryErr.Message);
    }

    [Fact]
    public async Task TransactionalPaymentAutoCancelSurvivesConcurrentReplayAndRollsBackOnConcurrencyConflict()
    {
        await using var factory = new CatalogApiFactory();
        using var client = factory.CreateClient();
        const string cartId = "TX-CANCEL-CART";
        const string token = "tx-cancel-secret";
        const string barcode = "6223000777888";

        await factory.InDatabaseAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            await DbInitializer.SeedDefaultPaymentMethodsAsync(db);
            db.Carts.Add(new Cart { Id = cartId, TokenHash = TokenHasher.HashToken(token), BatteryPct = 90 });
            var cat = new Category { Id = Guid.NewGuid(), NameAr = "فئة", NameEn = "Cat" };
            var prod = new Product { Id = Guid.NewGuid(), CategoryId = cat.Id, NameAr = "صنف", NameEn = "Item" };
            db.Categories.Add(cat);
            db.Products.Add(prod);
            db.ProductVariants.Add(new ProductVariant { Id = Guid.NewGuid(), ProductId = prod.Id, Barcode = barcode, WeightG = 100, PriceMinor = 2500 });
            await db.SaveChangesAsync();
        });

        await using var hub = CreateCartHub(factory);
        await using var staffHub = CreateCartHub(factory, UserRoles.Staff);
        var cashierEvents = Channel.CreateUnbounded<CashierQueueItemResponse>();
        staffHub.On<CashierQueueItemResponse>("CashierPaymentUpdated", item => cashierEvents.Writer.TryWrite(item));
        await hub.StartAsync();
        await staffHub.StartAsync();
        await staffHub.InvokeAsync("JoinCashierQueueGroup");

        await hub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", cartId, token);
        var session = await hub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());

        var bootId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var add1 = await hub.InvokeAsync<CartMovementResult>("ReportCartMovement", session.SessionId,
            new CartMovementRequest(Guid.NewGuid(), Guid.NewGuid(), 1, bootId, now, now,
                [new(CartItemAction.Enter, barcode, CartItemSource.Scanner)], new BasketWeightDto(0, 100, true)));
        var itemId = Assert.Single(add1.Session.Items).Id;

        // 1. Start pending cash payment, then simulate concurrency failure on RemoveSessionItem -> payment MUST stay Pending!
        var p1 = await hub.InvokeAsync<PaymentInitiationResponse>("InitiatePayment", session.SessionId, new InitiatePaymentRequest("cash", "cash-1"));
        Assert.Equal(PaymentStatus.Pending, p1.Payment.Status);
        _ = await ReadChannelAsync(cashierEvents.Reader); // queued

        factory.SimulateSessionWriteRace = true;
        await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync<CartSummaryResponse>("RemoveSessionItem", session.SessionId, itemId));
        var stillPending = await hub.InvokeAsync<PaymentTransactionResponse?>("GetSessionPayment", session.SessionId);
        Assert.Equal(PaymentStatus.Pending, stillPending!.Status);

        // 2. Retry RemoveSessionItem -> atomically marks RemovalRequestedAt AND cancels pending cash payment + notifies cashier queue!
        var removalSummary = await hub.InvokeAsync<CartSummaryResponse>("RemoveSessionItem", session.SessionId, itemId);
        Assert.NotNull(Assert.Single(removalSummary.Items).RemovalRequestedAt);
        Assert.Null(removalSummary.ActivePayment);
        Assert.Equal(PaymentStatus.Cancelled, removalSummary.LastPayment?.Status);
        var cancelledNotif = await ReadChannelAsync(cashierEvents.Reader);
        Assert.Equal(PaymentStatus.Cancelled, cancelledNotif.Status);
        Assert.False(cashierEvents.Reader.TryRead(out _));

        // 3. Cancel removal intent, start another pending cash payment, then trigger concurrent movement replay race!
        await hub.InvokeAsync<CartSummaryResponse>("CancelItemRemoval", session.SessionId, itemId);
        var p2 = await hub.InvokeAsync<PaymentInitiationResponse>("InitiatePayment", session.SessionId, new InitiatePaymentRequest("cash", "cash-2"));
        Assert.Equal(PaymentStatus.Pending, p2.Payment.Status);
        _ = await ReadChannelAsync(cashierEvents.Reader); // queued

        factory.SimulateMovementRace = true;
        var moveEventId = Guid.NewGuid();
        var moveResult = await hub.InvokeAsync<CartMovementResult>("ReportCartMovement", session.SessionId,
            new CartMovementRequest(moveEventId, Guid.NewGuid(), 2, bootId, now.AddSeconds(1), now.AddSeconds(1),
                [new(CartItemAction.Enter, barcode, CartItemSource.Scanner)], new BasketWeightDto(100, 200, true)));

        Assert.Equal(2, moveResult.Session.Items.Count);
        Assert.Null(moveResult.Session.ActivePayment);
        Assert.Equal(PaymentStatus.Cancelled, moveResult.Session.LastPayment?.Status);

        // Cashier queue received exactly ONE cancellation notification from the winning request.
        var p2Cancelled = await ReadChannelAsync(cashierEvents.Reader);
        Assert.Equal(p2.Payment.Id, p2Cancelled.PaymentId);
        Assert.Equal(PaymentStatus.Cancelled, p2Cancelled.Status);
        await Task.Delay(100);
        Assert.False(cashierEvents.Reader.TryRead(out _));
    }

    [Fact]
    public async Task RateLimitingEnforcesConfiguredLimitsOnTelemetryAuthAndPaymentWebhooks()
    {
        await using var factory = new CatalogApiFactory
        {
            CartTelemetryRateLimitPerMinute = 2,
            AuthEndpointsRateLimitPerMinute = 2,
            PaymentWebhooksRateLimitPerMinute = 2
        };
        using var client = factory.CreateClient();
        const string cartId = "RL-CART";
        const string token = "rl-secret";
        await factory.InDatabaseAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            db.Carts.Add(new Cart { Id = cartId, TokenHash = TokenHasher.HashToken(token) });
            await db.SaveChangesAsync();
        });

        // 1. CartHardwareTelemetry policy
        for (var i = 0; i < 2; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/carts/{cartId}/telemetry")
            {
                Content = JsonContent.Create(new UpdateCartTelemetryRequest(BatteryPct: 90, SwVersion: null))
            };
            req.Headers.Add("X-Cart-Token", token);
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(req)).StatusCode);
        }
        using (var overReq = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/carts/{cartId}/telemetry")
        {
            Content = JsonContent.Create(new UpdateCartTelemetryRequest(BatteryPct: 89, SwVersion: null))
        })
        {
            overReq.Headers.Add("X-Cart-Token", token);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await client.SendAsync(overReq)).StatusCode);
        }

        // 2. AuthEndpoints policy
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest("none@sare.test", "badpass"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest("none@sare.test", "badpass"))).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest("none@sare.test", "badpass"))).StatusCode);

        // 3. PaymentWebhooks policy
        for (var i = 0; i < 2; i++)
        {
            using var hookReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/payments/webhooks/transfer-inbox")
            {
                Content = JsonContent.Create(new TransferInboxRequest("instapay", "Hello", $"evt-{i}"))
            };
            hookReq.Headers.Add("X-Transfer-Secret", factory.TransferInboxSecret);
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(hookReq)).StatusCode);
        }
        using (var overHook = new HttpRequestMessage(HttpMethod.Post, "/api/v1/payments/webhooks/transfer-inbox")
        {
            Content = JsonContent.Create(new TransferInboxRequest("instapay", "Hello", "evt-over"))
        })
        {
            overHook.Headers.Add("X-Transfer-Secret", factory.TransferInboxSecret);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await client.SendAsync(overHook)).StatusCode);
        }
    }

    [Fact]
    public async Task AuthEndpointsEmitRfc7807ProblemDetailsTrimNfcAndValidateRevoke()
    {
        await using var factory = new CatalogApiFactory { UseApplicationJwt = true };
        using var client = factory.CreateClient();
        await factory.InDatabaseAsync(db => db.Database.EnsureCreatedAsync());
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var roles = scope.ServiceProvider.GetRequiredService<RoleManager<Role>>();
            foreach (var role in UserRoles.All) await roles.CreateAsync(new Role(role));
        }

        // 1. Register first customer with NFC-TRIM
        var okReg = await client.PostAsJsonAsync("/api/v1/auth/register",
            new RegisterRequest("First", "first@sare.test", "Password123!", "NFC-TRIM"));
        Assert.Equal(HttpStatusCode.OK, okReg.StatusCode);
        var auth = (await okReg.Content.ReadFromJsonAsync<AuthResponse>())!;

        // 2. Registering second user with padded "  NFC-TRIM  " fails cleanly with 400 ProblemDetails (NOT 500!)
        var dupNfcResp = await client.PostAsJsonAsync("/api/v1/auth/register",
            new RegisterRequest("Second", "second@sare.test", "Password123!", "  NFC-TRIM  "));
        Assert.Equal(HttpStatusCode.BadRequest, dupNfcResp.StatusCode);
        Assert.Equal("application/problem+json", dupNfcResp.Content.Headers.ContentType?.MediaType);
        var dupProblem = await dupNfcResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("NFC_UID_ALREADY_EXISTS", dupProblem.GetProperty("errorCode").GetString());
        Assert.True(dupProblem.TryGetProperty("traceId", out _));

        // 3. Invalid login / NFC / malformed refresh token emit 401 ProblemDetails
        var badLogin = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest("first@sare.test", "wrong"));
        Assert.Equal(HttpStatusCode.Unauthorized, badLogin.StatusCode);
        Assert.Equal("application/problem+json", badLogin.Content.Headers.ContentType?.MediaType);
        Assert.Equal("INVALID_CREDENTIALS", (await badLogin.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());

        var badNfc = await client.PostAsJsonAsync("/api/v1/auth/login-nfc", new NfcLoginRequest("UNKNOWN-NFC"));
        Assert.Equal(HttpStatusCode.Unauthorized, badNfc.StatusCode);
        Assert.Equal("application/problem+json", badNfc.Content.Headers.ContentType?.MediaType);

        var badRefresh = await client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshTokenRequest("not-a-jwt", "bad-refresh"));
        Assert.Equal(HttpStatusCode.Unauthorized, badRefresh.StatusCode);
        Assert.Equal("application/problem+json", badRefresh.Content.Headers.ContentType?.MediaType);

        // 4. Revoke rejects whitespace token with 400 ProblemDetails
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        var blankRevoke = await client.PostAsJsonAsync("/api/v1/auth/revoke", "   ");
        Assert.Equal(HttpStatusCode.BadRequest, blankRevoke.StatusCode);
        Assert.Equal("application/problem+json", blankRevoke.Content.Headers.ContentType?.MediaType);

        // 5. /me returns 404 ProblemDetails if user record is deleted after token issuance
        await factory.InDatabaseAsync(async db =>
        {
            var user = await db.Users.SingleAsync(u => u.Id == auth.Id);
            db.Users.Remove(user);
            await db.SaveChangesAsync();
        });
        var meResp = await client.GetAsync("/api/v1/auth/me");
        Assert.Equal(HttpStatusCode.NotFound, meResp.StatusCode);
        Assert.Equal("application/problem+json", meResp.Content.Headers.ContentType?.MediaType);
        Assert.Equal("USER_NOT_FOUND", (await meResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task ProductionJwtValidationAndCorsConfigurationEnforceSecurityGuards()
    {
        var prodEnv = new StubHostEnvironment { EnvironmentName = Environments.Production };

        // Dev placeholder secret in Production throws
        var badConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:SecretKey"] = "sare_super_secret_jwt_key_which_should_be_long_and_secure_2026!"
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddApiServices(badConfig, prodEnv));

        // Short secret in Production throws
        var shortConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:SecretKey"] = "too-short"
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddApiServices(shortConfig, prodEnv));

        // Cors:AllowedOrigins restricts origins when configured in Production
        await using var corsFactory = new ProductionCorsFactory(["https://admin.sare.test"]);
        using var client = corsFactory.CreateClient();
        await corsFactory.InDatabaseAsync(db => db.Database.EnsureCreatedAsync());

        using var allowedPreflight = new HttpRequestMessage(HttpMethod.Options, "/health");
        allowedPreflight.Headers.Add("Origin", "https://admin.sare.test");
        allowedPreflight.Headers.Add("Access-Control-Request-Method", "GET");
        var allowedResp = await client.SendAsync(allowedPreflight);
        Assert.True(allowedResp.Headers.TryGetValues("Access-Control-Allow-Origin", out var allowedVals));
        Assert.Contains("https://admin.sare.test", allowedVals);

        using var blockedPreflight = new HttpRequestMessage(HttpMethod.Options, "/health");
        blockedPreflight.Headers.Add("Origin", "https://evil.example");
        blockedPreflight.Headers.Add("Access-Control-Request-Method", "GET");
        var blockedResp = await client.SendAsync(blockedPreflight);
        Assert.False(blockedResp.Headers.Contains("Access-Control-Allow-Origin"));

        // Empty Cors:AllowedOrigins in Production also blocks cross-origin requests
        await using var defaultProdFactory = new ProductionCorsFactory();
        using var defaultProdClient = defaultProdFactory.CreateClient();
        await defaultProdFactory.InDatabaseAsync(db => db.Database.EnsureCreatedAsync());
        using var defaultPreflight = new HttpRequestMessage(HttpMethod.Options, "/health");
        defaultPreflight.Headers.Add("Origin", "https://evil.example");
        defaultPreflight.Headers.Add("Access-Control-Request-Method", "GET");
        var defaultResp = await defaultProdClient.SendAsync(defaultPreflight);
        Assert.False(defaultResp.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task CashierQueueBatchExpiresOverdueAndClockInjectionDrivesTimestamps()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        await using var factory = new CatalogApiFactory { TimeProviderOverride = clock };
        using var client = factory.CreateClient();
        const string cart1 = "QUEUE-CART-1";
        const string cart2 = "QUEUE-CART-2";
        const string token = "queue-secret";
        var custId = Guid.NewGuid();
        var barcode = "6223000555111";

        await factory.InDatabaseAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            await DbInitializer.SeedDefaultPaymentMethodsAsync(db);
            db.Users.Add(new User { Id = custId, Name = "Queue Customer", Email = "q@sare.test", UserName = "q@sare.test", NfcUid = "NFC-Q1", IsActive = true, CreatedAt = clock.GetUtcNow().UtcDateTime });
            db.Carts.AddRange(
                new Cart { Id = cart1, TokenHash = TokenHasher.HashToken(token) },
                new Cart { Id = cart2, TokenHash = TokenHasher.HashToken(token) });
            var cat = new Category { Id = Guid.NewGuid(), NameAr = "فئة", NameEn = "Cat" };
            var prod = new Product { Id = Guid.NewGuid(), CategoryId = cat.Id, NameAr = "صنف", NameEn = "Item" };
            db.Categories.Add(cat);
            db.Products.Add(prod);
            db.ProductVariants.Add(new ProductVariant { Id = Guid.NewGuid(), ProductId = prod.Id, Barcode = barcode, WeightG = 100, PriceMinor = 3000 });
            await db.SaveChangesAsync();
        });

        await using var hub1 = CreateCartHub(factory);
        await using var hub2 = CreateCartHub(factory);
        await hub1.StartAsync();
        await hub2.StartAsync();
        await hub1.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", cart1, token);
        await hub2.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", cart2, token);

        var s1 = await hub1.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest("NFC-Q1"));
        Assert.Equal(clock.GetUtcNow().UtcDateTime, s1.StartedAt);
        var s2 = await hub2.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());

        var t0 = clock.GetUtcNow().UtcDateTime;
        await hub1.InvokeAsync<CartMovementResult>("ReportCartMovement", s1.SessionId,
            new CartMovementRequest(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), t0, t0,
                [new(CartItemAction.Enter, barcode, CartItemSource.Scanner)], new BasketWeightDto(0, 100, true)));
        await hub2.InvokeAsync<CartMovementResult>("ReportCartMovement", s2.SessionId,
            new CartMovementRequest(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), t0, t0,
                [new(CartItemAction.Enter, barcode, CartItemSource.Scanner)], new BasketWeightDto(0, 100, true)));

        // Initiate cash on cart1 at t=0, advance 10 minutes, initiate cash on cart2 at t=+10m
        var p1 = await hub1.InvokeAsync<PaymentInitiationResponse>("InitiatePayment", s1.SessionId, new InitiatePaymentRequest("cash", "q-1"));
        clock.Advance(TimeSpan.FromMinutes(10));
        var p2 = await hub2.InvokeAsync<PaymentInitiationResponse>("InitiatePayment", s2.SessionId, new InitiatePaymentRequest("cash", "q-2"));

        // Advance another 6 minutes (p1 expired at 15m, p2 expires at 25m)
        clock.Advance(TimeSpan.FromMinutes(6));

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.CreateToken(UserRoles.Staff));
        var queue = await client.GetFromJsonAsync<List<CashierQueueItemResponse>>("/api/v1/payments/pending");
        var only = Assert.Single(queue!);
        Assert.Equal(p2.Payment.Id, only.PaymentId);
        Assert.Equal(cart2, only.CartId);

        // Verify p1 transitioned to Expired in DB
        await factory.InDatabaseAsync(async db =>
        {
            var tx1 = await db.PaymentTransactions.SingleAsync(t => t.Id == p1.Payment.Id);
            Assert.Equal(PaymentStatus.Expired, tx1.Status);
            Assert.Equal(clock.GetUtcNow().UtcDateTime, tx1.UpdatedAtUtc);
        });
    }

    [Fact]
    public async Task DbInitializerSeedsAll7ProductsBothCartIdsWithTokenAnd3NfcCustomersWithWallets()
    {
        await using var factory = new CatalogApiFactory();
        using var client = factory.CreateClient();
        const string devToken = "dev-seed-token-123";

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.EnsureCreatedAsync();

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DefaultCart:HardwareToken"] = devToken
                })
                .Build();

            var initializer = new DbInitializer(
                scope.ServiceProvider.GetRequiredService<RoleManager<Role>>(),
                scope.ServiceProvider.GetRequiredService<UserManager<User>>(),
                db,
                config,
                scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<DbInitializer>>());
            await initializer.SeedAsync();
            // Idempotent second run
            await initializer.SeedAsync();
        }

        await factory.InDatabaseAsync(async db =>
        {
            Assert.Equal(7, await db.ProductVariants.CountAsync());
            var cartUnderscore = await db.Carts.SingleAsync(c => c.Id == "CART_01");
            var cartHyphen = await db.Carts.SingleAsync(c => c.Id == "CART-01");
            Assert.True(TokenHasher.VerifyToken(devToken, cartUnderscore.TokenHash!));
            Assert.True(TokenHasher.VerifyToken(devToken, cartHyphen.TokenHash!));

            foreach (var nfc in new[] { "04:A2:19:7C", "04:B8:44:2E", "NFC-TEST" })
            {
                var user = await db.Users.SingleOrDefaultAsync(u => u.NfcUid == nfc);
                Assert.NotNull(user);
                var wallet = await db.UserWallets.SingleOrDefaultAsync(w => w.UserId == user.Id);
                Assert.NotNull(wallet);
                Assert.Equal(50_000, wallet.BalanceMinor);
            }
        });

        // Verify CART-01 can join SignalR hub with devToken and start session for NFC-TEST
        await using var hub = CreateCartHub(factory);
        await hub.StartAsync();
        Assert.Null(await hub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", "CART-01", devToken));
        var session = await hub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest("NFC-TEST"));
        Assert.Equal("Omar Khaled", session.UserName);
    }

    [Fact]
    public async Task GetReceiptEdgeCasesEnforceOwnershipStatusAndWalletReceipts()
    {
        await using var factory = new CatalogApiFactory();
        using var client = factory.CreateClient();
        var custA = Guid.NewGuid();
        var custB = Guid.NewGuid();
        const string cartId = "RCP-CART";
        const string token = "rcp-secret";
        const string barcode = "6223000888999";

        await factory.InDatabaseAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            await DbInitializer.SeedDefaultPaymentMethodsAsync(db);
            db.Users.AddRange(
                new User { Id = custA, Name = "Cust A", Email = "ca@sare.test", UserName = "ca@sare.test", NfcUid = "NFC-A", IsActive = true },
                new User { Id = custB, Name = "Cust B", Email = "cb@sare.test", UserName = "cb@sare.test", NfcUid = "NFC-B", IsActive = true });
            db.Carts.Add(new Cart { Id = cartId, TokenHash = TokenHasher.HashToken(token) });
            var cat = new Category { Id = Guid.NewGuid(), NameAr = "فئة", NameEn = "Cat" };
            var prod = new Product { Id = Guid.NewGuid(), CategoryId = cat.Id, NameAr = "صنف", NameEn = "Item" };
            db.Categories.Add(cat);
            db.Products.Add(prod);
            db.ProductVariants.Add(new ProductVariant { Id = Guid.NewGuid(), ProductId = prod.Id, Barcode = barcode, WeightG = 100, PriceMinor = 4000 });
            await db.SaveChangesAsync();
        });

        // 1. Non-existent receipt -> 404
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.CreateToken(UserRoles.Customer, subject: custA.ToString()));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/payments/{Guid.NewGuid()}/receipt")).StatusCode);

        // 2. Pending payment receipt -> 409 RECEIPT_NOT_AVAILABLE
        await using var hub = CreateCartHub(factory);
        await hub.StartAsync();
        await hub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", cartId, token);
        var session = await hub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest("NFC-A"));
        var now = DateTime.UtcNow;
        // Add 2 units, then physically exit 1 unit so only 1 remains on final receipt
        await hub.InvokeAsync<CartMovementResult>("ReportCartMovement", session.SessionId,
            new CartMovementRequest(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), now, now,
                [new(CartItemAction.Enter, barcode, CartItemSource.Scanner), new(CartItemAction.Enter, barcode, CartItemSource.Scanner)],
                new BasketWeightDto(0, 200, true)));
        await hub.InvokeAsync<CartMovementResult>("ReportCartMovement", session.SessionId,
            new CartMovementRequest(Guid.NewGuid(), Guid.NewGuid(), 2, Guid.NewGuid(), now.AddSeconds(1), now.AddSeconds(1),
                [new(CartItemAction.Exit, barcode, CartItemSource.Vision, 0.99f)],
                new BasketWeightDto(200, 100, true)));

        var pending = await hub.InvokeAsync<PaymentInitiationResponse>("InitiatePayment", session.SessionId, new InitiatePaymentRequest("cash", "rcp-1"));
        var pendingReceiptResp = await client.GetAsync($"/api/v1/payments/{pending.Payment.Id}/receipt");
        Assert.Equal(HttpStatusCode.Conflict, pendingReceiptResp.StatusCode);
        Assert.Equal("RECEIPT_NOT_AVAILABLE", (await pendingReceiptResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());

        // Complete via mock_instant after cancelling pending cash
        await hub.InvokeAsync<PaymentTransactionResponse>("CancelPayment", session.SessionId, pending.Payment.Id);
        var paid = await hub.InvokeAsync<PaymentInitiationResponse>("InitiatePayment", session.SessionId, new InitiatePaymentRequest("mock_instant", "rcp-2"));
        Assert.Equal(PaymentStatus.Succeeded, paid.Payment.Status);

        // Other customer gets 403
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.CreateToken(UserRoles.Customer, subject: custB.ToString()));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/v1/payments/{paid.Payment.Id}/receipt")).StatusCode);

        // Staff gets 200 and sees only the 1 non-removed item (4000 minor)
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.CreateToken(UserRoles.Staff));
        var staffReceipt = await client.GetFromJsonAsync<PaymentReceiptResponse>($"/api/v1/payments/{paid.Payment.Id}/receipt");
        Assert.NotNull(staffReceipt);
        Assert.Equal(4000, staffReceipt.AmountMinor);
        Assert.Single(staffReceipt.Items);

        // Wallet top-up receipt (SessionId == null) returns 200 with empty items
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.CreateToken(UserRoles.Customer, subject: custA.ToString()));
        var topUpResp = await client.PostAsJsonAsync("/api/v1/wallets/me/topup", new WalletTopUpRequest("mock_instant", 2000, "topup-rcp-1"));
        Assert.Equal(HttpStatusCode.OK, topUpResp.StatusCode);
        var topUpTx = await topUpResp.Content.ReadFromJsonAsync<PaymentTransactionResponse>();
        var topUpReceipt = await client.GetFromJsonAsync<PaymentReceiptResponse>($"/api/v1/payments/{topUpTx!.Id}/receipt");
        Assert.Null(topUpReceipt!.SessionId);
        Assert.Null(topUpReceipt.CartId);
        Assert.Empty(topUpReceipt.Items);
        Assert.Equal(2000, topUpReceipt.AmountMinor);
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

    private static async Task<T> ReadChannelAsync<T>(ChannelReader<T> reader)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await reader.ReadAsync(cts.Token);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        throw new TimeoutException("Condition was not met before timeout.");
    }

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _utcNow = start;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class StubHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "SARE.Api";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private sealed class ProductionCorsFactory(string[] allowedOrigins) : Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>
    {
        private readonly Microsoft.Data.Sqlite.SqliteConnection _connection = new("Data Source=:memory:");

        public ProductionCorsFactory() : this([]) { }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            _connection.Open();
            builder.UseEnvironment(Environments.Production);
            builder.UseSetting("Jwt:SecretKey", "production_test_unique_jwt_secret_key_with_32_plus_bytes_2026!");
            builder.UseSetting("Payments:TransferInboxSecret", "production_test_unique_transfer_secret_2026!");
            builder.UseSetting("Database:ApplyMigrationsOnStartup", "false");
            builder.UseSetting("Database:SeedOnStartup", "false");
            for (var i = 0; i < allowedOrigins.Length; i++)
                builder.UseSetting($"Cors:AllowedOrigins:{i}", allowedOrigins[i]);
            builder.ConfigureServices(services =>
            {
                var descriptors = services.Where(d =>
                    d.ServiceType == typeof(AppDbContext) ||
                    d.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                    d.ServiceType.IsGenericType && d.ServiceType.GetGenericTypeDefinition() == typeof(Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsConfiguration<>)).ToList();
                foreach (var d in descriptors) services.Remove(d);
                services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));
            });
        }

        public async Task InDatabaseAsync(Func<AppDbContext, Task> action)
        {
            await using var scope = Services.CreateAsyncScope();
            await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
