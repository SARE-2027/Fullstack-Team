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

    private static async Task<CartFleetItemResponse> WaitForCartEventAsync(
        ConcurrentQueue<CartFleetItemResponse> queue,
        Func<CartFleetItemResponse, bool> predicate,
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
        throw new TimeoutException("Timed out waiting for expected CartUpdated SignalR event.");
    }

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
        var createResp = await _client.PostAsJsonAsync("/api/v1/admin/carts", new CreateCartRequest("2.0.0"));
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

        // 4. GET /api/v1/admin/carts and GET /api/v1/admin/carts/{id} return complete live state
        var fleet = (await _client.GetFromJsonAsync<List<CartFleetItemResponse>>("/api/v1/admin/carts"))!;
        var listed = Assert.Single(fleet, c => c.CartId == created.CartId);
        Assert.True(listed.IsOnline);
        Assert.True(listed.HasActiveSession);
        Assert.Equal((short)82, listed.BatteryPct);

        var single = (await _client.GetFromJsonAsync<CartFleetItemResponse>($"/api/v1/admin/carts/{created.CartId}"))!;
        Assert.Equal(created.CartId, single.CartId);
        Assert.Equal(session.SessionId, single.ActiveSessionId);

        // 5. Staff can read dashboard summary, but cannot hit admin cart endpoints
        AuthorizeAs(UserRoles.Staff);
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.GetAsync("/api/v1/admin/carts")).StatusCode);
        var dashboard = (await _client.GetFromJsonAsync<CartDashboardSummaryResponse>("/api/v1/dashboard/carts/summary"))!;
        Assert.Equal(1, dashboard.Total);
        Assert.Equal(1, dashboard.Active);
        Assert.Equal(1, dashboard.Online);
        Assert.Equal(1, dashboard.InUse);
        Assert.Equal(0, dashboard.LowBattery);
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
        var created = (await (await _client.PostAsJsonAsync("/api/v1/admin/carts", new CreateCartRequest("2.0.0")))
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
        var chargedStillDisabled = await _client.GetFromJsonAsync<CartFleetItemResponse>($"/api/v1/admin/carts/{created.CartId}");
        Assert.Equal("disabled", chargedStillDisabled!.Status);
        Assert.False(chargedStillDisabled.IsLowBattery);

        // Admin re-enables cart -> CartUpdated broadcasts active and StartSession works again
        var patchResp = await _client.PatchAsJsonAsync(
            $"/api/v1/admin/carts/{created.CartId}/status",
            new UpdateCartStatusRequest(CartStatus.Active));
        Assert.Equal(HttpStatusCode.OK, patchResp.StatusCode);

        var reEnabledEvent = await WaitForCartEventAsync(adminUpdates, x => x.CartId == created.CartId && x.Status == "active" && x.BatteryPct == 85);
        Assert.True(reEnabledEvent.IsOnline);

        var nextSession = await cartHub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());
        Assert.Equal("open", nextSession.Status);
    }

    [Fact]
    public async Task IdleCartGoingOfflineBroadcastsCartUpdatedOnceAndRemainsActive()
    {
        var adminUpdates = new ConcurrentQueue<CartFleetItemResponse>();
        await using var adminHub = CreateHub(UserRoles.Admin);
        adminHub.On<CartFleetItemResponse>("CartUpdated", item => adminUpdates.Enqueue(item));
        await adminHub.StartAsync();
        await adminHub.InvokeAsync("JoinSessionsGroup");

        AuthorizeAs(UserRoles.Admin);
        var created = (await (await _client.PostAsJsonAsync("/api/v1/admin/carts", new CreateCartRequest("2.0.0")))
            .Content.ReadFromJsonAsync<CartRegistrationResponse>())!;

        // Send HTTP telemetry fallback -> cart becomes Online
        using var req = new HttpRequestMessage(HttpMethod.Patch, $"/api/carts/{created.CartId}")
        {
            Content = JsonContent.Create(new UpdateCartTelemetryRequest(BatteryPct: 75, SwVersion: null))
        };
        req.Headers.Add("X-Cart-Token", created.HardwareToken);
        var resp = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var onlineEvent = await WaitForCartEventAsync(adminUpdates, x => x.CartId == created.CartId && x.IsOnline);
        Assert.Equal("active", onlineEvent.Status);

        // Advance clock past OfflineThresholdSeconds (360s) -> BackgroundService pushes CartUpdated(IsOnline=false) ONCE!
        _clock.Advance(TimeSpan.FromSeconds(CartFleetRules.OfflineThresholdSeconds + 5));

        var monitor = _factory.Services.GetRequiredService<CartPresenceBackgroundService>();
        Assert.Equal(1, await monitor.SweepOnceAsync());

        var offlineEvent = await WaitForCartEventAsync(adminUpdates, x => x.CartId == created.CartId && !x.IsOnline);
        Assert.Equal("active", offlineEvent.Status);

        // Second sweep while still offline MUST NOT spam duplicate CartUpdated events
        Assert.Equal(0, await monitor.SweepOnceAsync());

        var summary = (await _client.GetFromJsonAsync<CartDashboardSummaryResponse>("/api/v1/dashboard/carts/summary"))!;
        Assert.Equal(1, summary.Total);
        Assert.Equal(1, summary.Active);
        Assert.Equal(0, summary.Disabled);
        Assert.Equal(0, summary.Online);
        Assert.Equal(1, summary.Offline);
    }

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _utcNow = start;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}
