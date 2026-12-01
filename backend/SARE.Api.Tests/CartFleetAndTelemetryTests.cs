using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using SARE.Api.Services;
using SARE.Application.Common;
using SARE.Application.DTOs.Cart;
using SARE.Application.DTOs.Shelves;
using SARE.Domain.Enums;
using SARE.Domain.Users;
using SARE.Infrastructure.Persistence;

namespace SARE.Api.Tests;

public sealed class CartFleetAndTelemetryTests : IAsyncLifetime
{
    private readonly MutableTimeProvider _clock = new(new DateTimeOffset(2026, 11, 30, 18, 0, 0, TimeSpan.Zero));
    private CatalogApiFactory _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _factory = new CatalogApiFactory { TimeProviderOverride = _clock };
        _client = _factory.CreateClient();
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    private void AuthorizeAs(string role) =>
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _factory.CreateToken(role));

    private HubConnection CreateHub(string? role = null) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(_factory.Server.BaseAddress, "/hubs/cart"), options =>
            {
                options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
                if (role is not null)
                    options.AccessTokenProvider = () => Task.FromResult<string?>(_factory.CreateToken(role));
            })
            .Build();

    private HubConnection CreateShelfHub(string? role = null) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(_factory.Server.BaseAddress, "/hubs/shelf"), options =>
            {
                options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
                if (role is not null)
                    options.AccessTokenProvider = () => Task.FromResult<string?>(_factory.CreateToken(role));
            })
            .Build();

    private static async Task<T> WaitForEventAsync<T>(
        ConcurrentQueue<T> queue,
        Func<T, bool> predicate,
        int timeoutMs = 4000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            while (queue.TryDequeue(out var item))
            {
                if (predicate(item)) return item;
            }
            await Task.Delay(25);
        }
        throw new TimeoutException($"Timed out waiting for expected {typeof(T).Name} SignalR event.");
    }

    private static Task<CartFleetItemResponse> WaitForCartEventAsync(
        ConcurrentQueue<CartFleetItemResponse> queue,
        Func<CartFleetItemResponse, bool> predicate,
        int timeoutMs = 4000) => WaitForEventAsync(queue, predicate, timeoutMs);

    [Fact]
    public async Task RegisterTelemetrySessionAndStatusBroadcastCartUpdatedToAdminsAndCart()
    {
        var adminUpdates = new ConcurrentQueue<CartFleetItemResponse>();
        var cartUpdates = new ConcurrentQueue<CartFleetItemResponse>();

        await using var adminHub = CreateHub(UserRoles.Admin);
        adminHub.On<CartFleetItemResponse>("CartUpdated", item => adminUpdates.Enqueue(item));
        await adminHub.StartAsync();
        await adminHub.InvokeAsync("JoinSessionsGroup");

        // 1. Admin creates cart -> CartUpdated broadcasts to admins immediately
        AuthorizeAs(UserRoles.Admin);
        var createResp = await _client.PostAsJsonAsync("/api/v1/carts", new CreateCartRequest("2.0.0"));
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var created = (await createResp.Content.ReadFromJsonAsync<CartRegistrationResponse>())!;

        var createdEvent = await WaitForCartEventAsync(adminUpdates, x => x.CartId == created.CartId);
        Assert.Equal("active", createdEvent.Status);
        Assert.Equal("2.0.0", createdEvent.SwVersion);
        Assert.False(createdEvent.IsOnline);
        Assert.False(createdEvent.HasActiveSession);

        // 2. Cart joins hub and sends telemetry -> both admin and cart receive CartUpdated
        await using var cartHub = CreateHub();
        cartHub.On<CartFleetItemResponse>("CartUpdated", item => cartUpdates.Enqueue(item));
        await cartHub.StartAsync();
        await cartHub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", created.CartId, created.HardwareToken);

        var telemetry = await cartHub.InvokeAsync<CartTelemetryResponse>(
            "UpdateCartTelemetry", new UpdateCartTelemetryRequest(BatteryPct: 82, SwVersion: "2.1.0"));
        Assert.Equal((short)82, telemetry.BatteryPct);
        Assert.Equal("active", telemetry.Status);

        var adminTelemetryEvent = await WaitForCartEventAsync(adminUpdates, x => x.CartId == created.CartId && x.BatteryPct == 82);
        Assert.True(adminTelemetryEvent.IsOnline);
        Assert.False(adminTelemetryEvent.IsLowBattery);
        Assert.Equal("2.1.0", adminTelemetryEvent.SwVersion);

        var cartTelemetryEvent = await WaitForCartEventAsync(cartUpdates, x => x.CartId == created.CartId && x.BatteryPct == 82);
        Assert.True(cartTelemetryEvent.IsOnline);

        // 3. Starting session broadcasts HasActiveSession = true
        var session = await cartHub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());
        var activeSessionEvent = await WaitForCartEventAsync(adminUpdates, x => x.CartId == created.CartId && x.HasActiveSession);
        Assert.Equal(session.SessionId, activeSessionEvent.ActiveSessionId);

        // 4. GET /api/v1/carts and GET /api/v1/carts/{id} return complete live state
        var fleet = (await _client.GetFromJsonAsync<List<CartFleetItemResponse>>("/api/v1/carts"))!;
        var listed = Assert.Single(fleet, c => c.CartId == created.CartId);
        Assert.True(listed.IsOnline);
        Assert.True(listed.HasActiveSession);
        Assert.Equal((short)82, listed.BatteryPct);

        var single = (await _client.GetFromJsonAsync<CartFleetItemResponse>($"/api/v1/carts/{created.CartId}"))!;
        Assert.Equal(created.CartId, single.CartId);
        Assert.Equal(session.SessionId, single.ActiveSessionId);

        // 5. Staff can read fleet & dashboard summary, but cannot provision new carts; Customer is forbidden
        AuthorizeAs(UserRoles.Staff);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/v1/carts")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.PostAsJsonAsync("/api/v1/carts", new CreateCartRequest("2.0.0"))).StatusCode);
        var dashboard = (await _client.GetFromJsonAsync<CartDashboardSummaryResponse>("/api/v1/dashboard/carts/summary"))!;
        Assert.Equal(1, dashboard.Total);
        Assert.Equal(1, dashboard.Active);
        Assert.Equal(1, dashboard.Online);
        Assert.Equal(1, dashboard.InUse);
        Assert.Equal(0, dashboard.LowBattery);

        AuthorizeAs(UserRoles.Customer);
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.GetAsync("/api/v1/carts")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.GetAsync("/api/v1/dashboard/carts/summary")).StatusCode);
    }

    [Fact]
    public async Task LowBatteryWithActiveSessionDoesNotKillSessionAndAutoDisablesOnCloseUntilAdminReEnables()
    {
        var adminUpdates = new ConcurrentQueue<CartFleetItemResponse>();
        await using var adminHub = CreateHub(UserRoles.Admin);
        adminHub.On<CartFleetItemResponse>("CartUpdated", item => adminUpdates.Enqueue(item));
        await adminHub.StartAsync();
        await adminHub.InvokeAsync("JoinSessionsGroup");

        AuthorizeAs(UserRoles.Admin);
        var created = (await (await _client.PostAsJsonAsync("/api/v1/carts", new CreateCartRequest("2.0.0")))
            .Content.ReadFromJsonAsync<CartRegistrationResponse>())!;

        await using var cartHub = CreateHub();
        await cartHub.StartAsync();
        await cartHub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", created.CartId, created.HardwareToken);

        // Open a session first
        var session = await cartHub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());

        // Drop battery to 8% while session is active -> cart stays active, session stays open, CartUpdated flags IsLowBattery
        var lowResp = await cartHub.InvokeAsync<CartTelemetryResponse>(
            "UpdateCartTelemetry", new UpdateCartTelemetryRequest(BatteryPct: 8, SwVersion: null));
        Assert.Equal("active", lowResp.Status);
        Assert.Equal(60, lowResp.NextReportIntervalSeconds);

        var lowEvent = await WaitForCartEventAsync(adminUpdates, x => x.CartId == created.CartId && x.IsLowBattery && x.HasActiveSession);
        Assert.Equal("active", lowEvent.Status);
        Assert.Equal((short)8, lowEvent.BatteryPct);

        // Close session -> cart automatically flips to disabled and broadcasts CartUpdated
        await cartHub.InvokeAsync<CartSummaryResponse>("CloseSession", session.SessionId);
        var disabledEvent = await WaitForCartEventAsync(adminUpdates, x => x.CartId == created.CartId && x.Status == "disabled" && !x.HasActiveSession);
        Assert.True(disabledEvent.IsLowBattery);

        // Starting a new session while disabled MUST fail
        var ex = await Assert.ThrowsAsync<HubException>(() =>
            cartHub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest()));
        Assert.Contains("BUSINESS_RULE_VIOLATION", ex.Message);

        // Charging battery back to 85% does NOT auto-enable until Admin explicitly re-enables
        await cartHub.InvokeAsync<CartTelemetryResponse>(
            "UpdateCartTelemetry", new UpdateCartTelemetryRequest(BatteryPct: 85, SwVersion: null));
        var chargedStillDisabled = await _client.GetFromJsonAsync<CartFleetItemResponse>($"/api/v1/carts/{created.CartId}");
        Assert.Equal("disabled", chargedStillDisabled!.Status);
        Assert.False(chargedStillDisabled.IsLowBattery);

        // Admin re-enables cart -> CartUpdated broadcasts active and StartSession works again
        var patchResp = await _client.PatchAsJsonAsync(
            $"/api/v1/carts/{created.CartId}/status",
            new UpdateCartStatusRequest(CartStatus.Active));
        Assert.Equal(HttpStatusCode.OK, patchResp.StatusCode);

        var reEnabledEvent = await WaitForCartEventAsync(adminUpdates, x => x.CartId == created.CartId && x.Status == "active" && x.BatteryPct == 85);
        Assert.True(reEnabledEvent.IsOnline);

        var nextSession = await cartHub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());
        Assert.Equal("open", nextSession.Status);
    }

    [Fact]
    public async Task HardwarePresenceMonitorBroadcastsOfflineOnceForBothCartsAndShelves()
    {
        var cartAdminUpdates = new ConcurrentQueue<CartFleetItemResponse>();
        await using var cartAdminHub = CreateHub(UserRoles.Admin);
        cartAdminHub.On<CartFleetItemResponse>("CartUpdated", item => cartAdminUpdates.Enqueue(item));
        await cartAdminHub.StartAsync();
        await cartAdminHub.InvokeAsync("JoinSessionsGroup");

        var shelfAdminUpdates = new ConcurrentQueue<ShelfSummaryResponse>();
        await using var shelfAdminHub = CreateShelfHub(UserRoles.Admin);
        shelfAdminHub.On<ShelfSummaryResponse>("ShelfUpdated", item => shelfAdminUpdates.Enqueue(item));
        await shelfAdminHub.StartAsync();
        await shelfAdminHub.InvokeAsync("JoinShelvesGroup");

        AuthorizeAs(UserRoles.Admin);
        var createdCart = (await (await _client.PostAsJsonAsync("/api/v1/carts", new CreateCartRequest("2.0.0")))
            .Content.ReadFromJsonAsync<CartRegistrationResponse>())!;
        var createdShelf = (await (await _client.PostAsJsonAsync("/api/v1/shelves", new CreateShelfRequest(Label: "Aisle-1")))
            .Content.ReadFromJsonAsync<ShelfRegistrationResponse>())!;

        // Send HTTP telemetry for both cart and shelf -> both become Online
        using var cartReq = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/carts/{createdCart.CartId}/telemetry")
        {
            Content = JsonContent.Create(new UpdateCartTelemetryRequest(BatteryPct: 75, SwVersion: null))
        };
        cartReq.Headers.Add("X-Cart-Token", createdCart.HardwareToken);
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(cartReq)).StatusCode);

        using var shelfReq = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/shelves/{createdShelf.ShelfId}/telemetry")
        {
            Content = JsonContent.Create(new UpdateShelfTelemetryRequest(BatteryPct: 80))
        };
        shelfReq.Headers.Add("X-Shelf-Token", createdShelf.HardwareToken);
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(shelfReq)).StatusCode);

        await WaitForCartEventAsync(cartAdminUpdates, x => x.CartId == createdCart.CartId && x.IsOnline);
        await WaitForEventAsync(shelfAdminUpdates, x => x.ShelfId == createdShelf.ShelfId && x.IsOnline);

        // Advance clock past OfflineThresholdSeconds (360s) -> single unified BackgroundService notifies BOTH once!
        _clock.Advance(TimeSpan.FromSeconds(CartFleetRules.OfflineThresholdSeconds + 5));

        var monitor = _factory.Services.GetRequiredService<HardwarePresenceBackgroundService>();
        Assert.Equal(2, await monitor.SweepOnceAsync());

        var offlineCart = await WaitForCartEventAsync(cartAdminUpdates, x => x.CartId == createdCart.CartId && !x.IsOnline);
        Assert.Equal("active", offlineCart.Status);

        var offlineShelf = await WaitForEventAsync(shelfAdminUpdates, x => x.ShelfId == createdShelf.ShelfId && !x.IsOnline);
        Assert.Equal("active", offlineShelf.Status);

        // Second sweep while still offline MUST NOT spam duplicate events
        Assert.Equal(0, await monitor.SweepOnceAsync());

        var summary = (await _client.GetFromJsonAsync<CartDashboardSummaryResponse>("/api/v1/dashboard/carts/summary"))!;
        Assert.Equal(1, summary.Total);
        Assert.Equal(1, summary.Active);
        Assert.Equal(0, summary.Disabled);
        Assert.Equal(0, summary.Online);
        Assert.Equal(1, summary.Offline);
    }

    [Fact]
    public async Task TelemetryRejectsCartWithMissingTokenHash()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            db.Carts.Add(new Domain.Cart.Cart { Id = "UNPROVISIONED-CART", TokenHash = string.Empty, BatteryPct = 90 });
            await db.SaveChangesAsync();
        });

        using var anonClient = _factory.CreateClient();
        var response = await anonClient.PatchAsJsonAsync(
            "/api/v1/carts/UNPROVISIONED-CART/telemetry",
            new UpdateCartTelemetryRequest(BatteryPct: 5, SwVersion: null, Status: CartStatus.Disabled));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        AuthorizeAs(UserRoles.Staff);
        var cart = (await _client.GetFromJsonAsync<CartFleetItemResponse>("/api/v1/carts/UNPROVISIONED-CART"))!;
        Assert.Equal("active", cart.Status);
        Assert.Equal((short)90, cart.BatteryPct);
    }

    [Fact]
    public async Task CartTelemetryEnforcesRateLimitWhenConfigured()
    {
        await using var limitedFactory = new CatalogApiFactory
        {
            TimeProviderOverride = _clock,
            CartTelemetryRateLimitPerMinute = 2
        };
        await limitedFactory.InDatabaseAsync(async db => await db.Database.EnsureCreatedAsync());
        using var adminClient = limitedFactory.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", limitedFactory.CreateToken(UserRoles.Admin));

        var created = (await (await adminClient.PostAsJsonAsync("/api/v1/carts", new CreateCartRequest("1.0")))
            .Content.ReadFromJsonAsync<CartRegistrationResponse>())!;

        using var deviceClient = limitedFactory.CreateClient();
        deviceClient.DefaultRequestHeaders.Add("X-Cart-Token", created.HardwareToken);

        Assert.Equal(HttpStatusCode.OK, (await deviceClient.PatchAsJsonAsync($"/api/v1/carts/{created.CartId}/telemetry",
            new UpdateCartTelemetryRequest(90, null))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await deviceClient.PatchAsJsonAsync($"/api/v1/carts/{created.CartId}/telemetry",
            new UpdateCartTelemetryRequest(89, null))).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await deviceClient.PatchAsJsonAsync($"/api/v1/carts/{created.CartId}/telemetry",
            new UpdateCartTelemetryRequest(88, null))).StatusCode);
    }

    [Fact]
    public async Task RotateCartTokenRequiresAdminReturnsNoStoreAndRevokesOldTokenImmediately()
    {
        AuthorizeAs(UserRoles.Admin);
        var created = (await (await _client.PostAsJsonAsync("/api/v1/carts", new CreateCartRequest("1.0")))
            .Content.ReadFromJsonAsync<CartRegistrationResponse>())!;

        // Staff cannot rotate hardware tokens
        AuthorizeAs(UserRoles.Staff);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await _client.PostAsync($"/api/v1/carts/{created.CartId}/rotate-token", content: null)).StatusCode);

        // Admin rotates token -> Cache-Control: no-store + new 64-char hex token
        AuthorizeAs(UserRoles.Admin);
        var rotateResp = await _client.PostAsync($"/api/v1/carts/{created.CartId}/rotate-token", content: null);
        Assert.Equal(HttpStatusCode.OK, rotateResp.StatusCode);
        Assert.True(rotateResp.Headers.CacheControl?.NoStore);
        var rotated = (await rotateResp.Content.ReadFromJsonAsync<CartTokenRotationResponse>())!;
        Assert.Equal(created.CartId, rotated.CartId);
        Assert.Equal(64, rotated.HardwareToken.Length);
        Assert.NotEqual(created.HardwareToken, rotated.HardwareToken);

        // Old token rejected immediately on HTTP telemetry and SignalR
        using var oldClient = _factory.CreateClient();
        oldClient.DefaultRequestHeaders.Add("X-Cart-Token", created.HardwareToken);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await oldClient.PatchAsJsonAsync($"/api/v1/carts/{created.CartId}/telemetry", new UpdateCartTelemetryRequest(80, null))).StatusCode);

        // New token works immediately on HTTP telemetry and SignalR
        using var newClient = _factory.CreateClient();
        newClient.DefaultRequestHeaders.Add("X-Cart-Token", rotated.HardwareToken);
        Assert.Equal(HttpStatusCode.OK,
            (await newClient.PatchAsJsonAsync($"/api/v1/carts/{created.CartId}/telemetry", new UpdateCartTelemetryRequest(80, null))).StatusCode);

        await using var cartHub = CreateHub();
        await cartHub.StartAsync();
        await Assert.ThrowsAsync<HubException>(() =>
            cartHub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", created.CartId, created.HardwareToken));
        Assert.Null(await cartHub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", created.CartId, rotated.HardwareToken));
    }

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _utcNow = start;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}
