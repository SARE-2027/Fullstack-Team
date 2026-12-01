using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SARE.Api.Services;
using SARE.Application.Common;
using SARE.Application.Common.DTOs;
using SARE.Application.Common.Interfaces;
using SARE.Application.DTOs.Cart;
using SARE.Application.DTOs.Shelves;
using SARE.Application.Services;
using SARE.Domain.Cart;
using SARE.Domain.Catalog;
using SARE.Domain.Enums;
using SARE.Infrastructure.Persistence;
using SARE.Infrastructure.Persistence.Repositories;

namespace SARE.Api.Tests;

public sealed class ShelfHardeningTests : IAsyncLifetime
{
    private const string BarcodeA = "6220000011111";
    private const string BarcodeB = "6220000022222";
    private readonly MutableTimeProvider _time = new(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
    private readonly CatalogApiFactory _factory;
    private HttpClient _client = null!;
    private Guid _variantAId;
    private Guid _variantBId;

    public ShelfHardeningTests()
    {
        _factory = new CatalogApiFactory { TimeProviderOverride = _time };
    }

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken("Admin"));
        await _factory.InDatabaseAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            var category = new Category { Id = Guid.NewGuid(), NameAr = "مخبوزات", NameEn = "Bakery" };
            var productA = new Product { Id = Guid.NewGuid(), CategoryId = category.Id, NameAr = "خبز", NameEn = "Bread" };
            var productB = new Product { Id = Guid.NewGuid(), CategoryId = category.Id, NameAr = "كيك", NameEn = "Cake" };
            _variantAId = Guid.NewGuid();
            _variantBId = Guid.NewGuid();
            db.Categories.Add(category);
            db.Products.AddRange(productA, productB);
            db.ProductVariants.AddRange(
                new ProductVariant { Id = _variantAId, ProductId = productA.Id, Barcode = BarcodeA, WeightG = 500, PriceMinor = 1500 },
                new ProductVariant { Id = _variantBId, ProductId = productB.Id, Barcode = BarcodeB, WeightG = 1000, PriceMinor = 3500 });
            await db.SaveChangesAsync();
        });
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task MultiCartPartialMatchAndReturnTrackAllMatchesAndSetResolvedReason()
    {
        var shelf = await CreateShelfAsync("MultiCart-Shelf", _variantAId);
        var cartA = await CreateCartAsync();
        var cartB = await CreateCartAsync();

        await using var shelfHub = CreateHub(_factory, "/hubs/shelf");
        await using var cartHubA = CreateHub(_factory, "/hubs/cart");
        await using var cartHubB = CreateHub(_factory, "/hubs/cart");
        await shelfHub.StartAsync();
        await cartHubA.StartAsync();
        await cartHubB.StartAsync();

        await shelfHub.InvokeAsync<ShelfSummaryResponse>("JoinShelfGroup", shelf.ShelfId, shelf.HardwareToken);
        await cartHubA.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", cartA.CartId, cartA.HardwareToken);
        await cartHubB.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", cartB.CartId, cartB.HardwareToken);

        await shelfHub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry",
            new UpdateShelfTelemetryRequest(CurrentWeightG: 5000));

        // Pick 3 units in one shelf movement (RemainingQuantity = 3).
        var pickup = await shelfHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 1, 5000, 3500, true, UtcNow()));

        // Cart A picks 1 unit -> RemainingQuantity = 2.
        var sessionA = await cartHubA.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());
        var enterA = await cartHubA.InvokeAsync<CartMovementResult>("ReportCartMovement", sessionA.SessionId,
            new CartMovementRequest(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), UtcNow(), UtcNow(),
                [new(CartItemAction.Enter, BarcodeA, CartItemSource.Vision, 0.96f)],
                new BasketWeightDto(0, 500, true)));
        Assert.Equal("Accepted", enterA.Movement.Status);

        // Cart B picks 1 unit -> RemainingQuantity = 1.
        var sessionB = await cartHubB.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());
        var enterB = await cartHubB.InvokeAsync<CartMovementResult>("ReportCartMovement", sessionB.SessionId,
            new CartMovementRequest(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), UtcNow(), UtcNow(),
                [new(CartItemAction.Enter, BarcodeA, CartItemSource.Vision, 0.96f)],
                new BasketWeightDto(0, 500, true)));
        Assert.Equal("Accepted", enterB.Movement.Status);

        await using var adminHub = CreateHub(_factory, "/hubs/shelf", "Admin");
        var movementUpdates = Listen<ShelfMovementResponse>(adminHub, "ShelfMovementUpdated");
        await adminHub.StartAsync();
        await adminHub.InvokeAsync("JoinShelvesGroup");

        // Remaining 1 unit is returned to the shelf -> status becomes Resolved (not ReturnedToShelf) with clear reason.
        var returnMove = await shelfHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 2, 3500, 4000, true, UtcNow()));
        Assert.Equal("Return", returnMove.Movement.MovementType);

        var broadcast1 = await ReadAsync(movementUpdates);
        var broadcast2 = await ReadAsync(movementUpdates);
        var pickupBroadcast = new[] { broadcast1, broadcast2 }.Single(m => m.Id == pickup.Movement.Id);
        Assert.Equal("Resolved", pickupBroadcast.ResolutionStatus);
        Assert.Equal("PARTIALLY_MATCHED_AND_RETURNED", pickupBroadcast.ReasonCode);
        Assert.NotNull(pickupBroadcast.Matches);
        Assert.Equal(2, pickupBroadcast.Matches!.Count);
        Assert.Contains(pickupBroadcast.Matches, m => m.SessionId == sessionA.SessionId && m.CartMovementId == enterA.Movement.MovementId && m.Quantity == 1);
        Assert.Contains(pickupBroadcast.Matches, m => m.SessionId == sessionB.SessionId && m.CartMovementId == enterB.Movement.MovementId && m.Quantity == 1);

        var movements = await _client.GetFromJsonAsync<List<ShelfMovementResponse>>(
            $"/api/v1/shelves/{shelf.ShelfId}/movements");
        var trackedPickup = movements!.Single(m => m.Id == pickup.Movement.Id);
        Assert.Equal("Resolved", trackedPickup.ResolutionStatus);
        Assert.Equal("PARTIALLY_MATCHED_AND_RETURNED", trackedPickup.ReasonCode);
        Assert.Equal(0, trackedPickup.RemainingQuantity);
        Assert.Equal(returnMove.Movement.Id, trackedPickup.CancelledByShelfMovementId);
        Assert.True(trackedPickup.IsMatched);
        Assert.NotNull(trackedPickup.Matches);
        Assert.Equal(2, trackedPickup.Matches!.Count);
        Assert.Contains(trackedPickup.Matches, m => m.SessionId == sessionA.SessionId && m.CartMovementId == enterA.Movement.MovementId && m.Quantity == 1);
        Assert.Contains(trackedPickup.Matches, m => m.SessionId == sessionB.SessionId && m.CartMovementId == enterB.Movement.MovementId && m.Quantity == 1);
    }

    [Fact]
    public async Task VariantReassignmentClosesOldOpenMovementsAndReturnFiltersByVariant()
    {
        var shelf = await CreateShelfAsync("Reassign-Shelf", _variantAId);
        await using var shelfHub = CreateHub(_factory, "/hubs/shelf");
        await shelfHub.StartAsync();
        await shelfHub.InvokeAsync<ShelfSummaryResponse>("JoinShelfGroup", shelf.ShelfId, shelf.HardwareToken);
        await shelfHub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry",
            new UpdateShelfTelemetryRequest(CurrentWeightG: 2000));

        // Open Pending pickup + open RequiresAttention anomaly on Variant A.
        var pickupA = await shelfHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 1, 2000, 1500, true, UtcNow()));
        var anomalyA = await shelfHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 2, 1500, 1300, true, UtcNow()));
        Assert.Equal(1, anomalyA.Shelf.PendingPickupCount);
        Assert.Equal(1, anomalyA.Shelf.OpenAttentionCount);

        // Reassign shelf from Variant A to Variant B -> old open movements must be closed with VARIANT_REASSIGNED.
        var assignResp = await _client.PutAsJsonAsync($"/api/v1/shelves/{shelf.ShelfId}/variant",
            new AssignShelfVariantRequest(_variantBId));
        Assert.Equal(HttpStatusCode.OK, assignResp.StatusCode);
        var reassigned = (await assignResp.Content.ReadFromJsonAsync<ShelfSummaryResponse>())!;
        Assert.Equal(0, reassigned.PendingPickupCount);
        Assert.Equal(0, reassigned.OpenAttentionCount);

        var movements = await _client.GetFromJsonAsync<List<ShelfMovementResponse>>(
            $"/api/v1/shelves/{shelf.ShelfId}/movements");
        Assert.All(movements!, m =>
        {
            Assert.Equal("Resolved", m.ResolutionStatus);
            Assert.Equal("VARIANT_REASSIGNED", m.ReasonCode);
            Assert.Equal(0, m.RemainingQuantity);
        });

        // Seed a legacy Pending pickup for Variant A and ensure a Return on Variant B does NOT close it.
        var legacyPickupId = Guid.NewGuid();
        await _factory.InDatabaseAsync(async db =>
        {
            db.ShelfMovements.Add(new ShelfMovement
            {
                Id = legacyPickupId, EventId = Guid.NewGuid(), Sequence = 3, ShelfId = shelf.ShelfId,
                VariantId = _variantAId, WeightBeforeG = 2000, WeightAfterG = 1500, WeightDeltaG = -500,
                EstimatedQuantityDelta = -1, RemainingQuantity = 1, MovementType = ShelfMovementType.Pickup,
                ResolutionStatus = ShelfMovementStatus.Pending, PayloadHash = "legacy",
                OccurredAtUtc = UtcNow(), CreatedAt = UtcNow()
            });
            var s = await db.Shelves.SingleAsync(x => x.Id == shelf.ShelfId);
            s.LastMovementSequence = 3;
            s.CurrentWeightG = 2000;
            s.EstimatedQuantity = 2;
            await db.SaveChangesAsync();
        });

        var returnB = await shelfHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 4, 2000, 3000, true, UtcNow()));
        Assert.Equal("Return", returnB.Movement.MovementType);

        await _factory.InDatabaseAsync(async db =>
        {
            var legacy = await db.ShelfMovements.SingleAsync(m => m.Id == legacyPickupId);
            Assert.Equal(ShelfMovementStatus.Pending, legacy.ResolutionStatus);
            Assert.Equal(1, legacy.RemainingQuantity);
            Assert.Null(legacy.CancelledByShelfMovementId);
        });
    }

    [Fact]
    public async Task OverdueLifecycleSupportsManualResolveReconcileAndBackgroundExpiration()
    {
        var shelf = await CreateShelfAsync("Overdue-Shelf", _variantAId);
        await using var shelfHub = CreateHub(_factory, "/hubs/shelf");
        await shelfHub.StartAsync();
        await shelfHub.InvokeAsync<ShelfSummaryResponse>("JoinShelfGroup", shelf.ShelfId, shelf.HardwareToken);
        await shelfHub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry",
            new UpdateShelfTelemetryRequest(CurrentWeightG: 5000));

        var p1 = await shelfHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 1, 5000, 4500, true, UtcNow()));
        var p2 = await shelfHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 2, 4500, 4000, true, UtcNow()));
        var p3 = await shelfHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 3, 4000, 3500, true, UtcNow()));

        // Advance 200 seconds so p1, p2, p3 are overdue (>180s), then add a fresh pickup p4.
        _time.Advance(TimeSpan.FromSeconds(200));
        var p4 = await shelfHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 4, 3500, 3000, true, UtcNow()));

        // 1. Manually resolve p1 via POST .../movements/{id}/resolve (idempotent on repeat).
        var resolveResp = await _client.PostAsync($"/api/v1/shelves/{shelf.ShelfId}/movements/{p1.Movement.Id}/resolve", null);
        Assert.Equal(HttpStatusCode.OK, resolveResp.StatusCode);
        var resolveRepeat = await _client.PostAsync($"/api/v1/shelves/{shelf.ShelfId}/movements/{p1.Movement.Id}/resolve", null);
        Assert.Equal(HttpStatusCode.OK, resolveRepeat.StatusCode);
        var summaryAfterSingle = (await resolveRepeat.Content.ReadFromJsonAsync<ShelfSummaryResponse>())!;
        Assert.Equal(3, summaryAfterSingle.PendingPickupCount);
        Assert.Equal(2, summaryAfterSingle.OverduePickupCount);

        // 2. Default reconcile (includeOverduePickups=false) does NOT close p2/p3; with true it DOES close overdue p2/p3 and keeps fresh p4.
        var normalReconcile = await _client.PostAsync($"/api/v1/shelves/{shelf.ShelfId}/reconcile", null);
        var afterNormal = (await normalReconcile.Content.ReadFromJsonAsync<ShelfSummaryResponse>())!;
        Assert.Equal(2, afterNormal.OverduePickupCount);

        var overdueReconcile = await _client.PostAsync(
            $"/api/v1/shelves/{shelf.ShelfId}/reconcile?includeOverduePickups=true", null);
        var afterOverdueReconcile = (await overdueReconcile.Content.ReadFromJsonAsync<ShelfSummaryResponse>())!;
        Assert.Equal(0, afterOverdueReconcile.OverduePickupCount);
        Assert.Equal(1, afterOverdueReconcile.PendingPickupCount); // p4 stays Pending!

        // 3. Advance past OverdueAutoExpireSeconds (86400s) and add one brand-new pickup p5; run ExpireOverduePickupsAsync.
        _time.Advance(TimeSpan.FromSeconds(86_500));
        var p5 = await shelfHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 5, 3000, 2500, true, UtcNow()));

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var expiredCount = await scope.ServiceProvider.GetRequiredService<IShelfService>().ExpireOverduePickupsAsync();
            Assert.Equal(1, expiredCount); // Only p4 expired; p5 is fresh!
        }

        var movements = await _client.GetFromJsonAsync<List<ShelfMovementResponse>>(
            $"/api/v1/shelves/{shelf.ShelfId}/movements");
        Assert.Equal("MANUALLY_RESOLVED", movements!.Single(m => m.Id == p1.Movement.Id).ReasonCode);
        Assert.Equal("OVERDUE_RECONCILED", movements!.Single(m => m.Id == p2.Movement.Id).ReasonCode);
        Assert.Equal("OVERDUE_EXPIRED", movements!.Single(m => m.Id == p4.Movement.Id).ReasonCode);
        Assert.Equal("Pending", movements!.Single(m => m.Id == p5.Movement.Id).ResolutionStatus);
    }

    [Fact]
    public async Task TelemetryRestockingUpdatesStockAndAlertsAreDeduplicatedUntilRecovery()
    {
        var shelf = await CreateShelfAsync("Alert-Shelf", _variantAId, lowStockThreshold: 2);
        await using var shelfHub = CreateHub(_factory, "/hubs/shelf");
        await using var adminHub = CreateHub(_factory, "/hubs/shelf", "Admin");
        var batteryAlerts = Listen<JsonElement>(adminHub, "LowShelfBatteryWarning");
        var stockAlerts = Listen<JsonElement>(adminHub, "LowShelfStockWarning");

        await shelfHub.StartAsync();
        await adminHub.StartAsync();
        await adminHub.InvokeAsync("JoinShelvesGroup");
        await shelfHub.InvokeAsync<ShelfSummaryResponse>("JoinShelfGroup", shelf.ShelfId, shelf.HardwareToken);

        // Restocking mode telemetry recalculates EstimatedQuantity directly.
        await _client.PatchAsJsonAsync($"/api/v1/shelves/{shelf.ShelfId}/status",
            new UpdateShelfStatusRequest(ShelfStatus.Restocking));
        var restockTel = await shelfHub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry",
            new UpdateShelfTelemetryRequest(CurrentWeightG: 3000));
        Assert.Equal(6, restockTel.EstimatedQuantity);
        await _client.PatchAsJsonAsync($"/api/v1/shelves/{shelf.ShelfId}/status",
            new UpdateShelfStatusRequest(ShelfStatus.Active));

        // Battery drops to 9% -> emits 1 alert. Repeated 8% and 14%->9% without recovery above 15% must NOT re-alert.
        await shelfHub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry", new UpdateShelfTelemetryRequest(BatteryPct: 9));
        var firstBatteryAlert = await ReadAsync(batteryAlerts);
        Assert.Equal(9, firstBatteryAlert.GetProperty("batteryPct").GetInt32());

        await shelfHub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry", new UpdateShelfTelemetryRequest(BatteryPct: 8));
        await shelfHub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry", new UpdateShelfTelemetryRequest(BatteryPct: 14));
        await shelfHub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry", new UpdateShelfTelemetryRequest(BatteryPct: 9));
        Assert.False(batteryAlerts.Reader.TryRead(out _));

        // Recover above AlertBatteryThresholdPct (15%) then drop again -> emits 1 new alert.
        await shelfHub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry", new UpdateShelfTelemetryRequest(BatteryPct: 20));
        await shelfHub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry", new UpdateShelfTelemetryRequest(BatteryPct: 7));
        var secondBatteryAlert = await ReadAsync(batteryAlerts);
        Assert.Equal(7, secondBatteryAlert.GetProperty("batteryPct").GetInt32());

        // Stock drops 6 -> 2 (<= threshold 2) -> emits 1 alert. Next drop 2 -> 1 must NOT spam.
        await shelfHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 1, 3000, 1000, true, UtcNow()));
        var firstStockAlert = await ReadAsync(stockAlerts);
        Assert.Equal(2, firstStockAlert.GetProperty("estimatedQuantity").GetInt32());

        await shelfHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 2, 1000, 500, true, UtcNow()));
        Assert.False(stockAlerts.Reader.TryRead(out _));

        // Return 2 units (1 -> 3, > threshold) resets flag, then drop 3 -> 2 alerts again.
        await shelfHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 3, 500, 1500, true, UtcNow()));
        await shelfHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 4, 1500, 1000, true, UtcNow()));
        var secondStockAlert = await ReadAsync(stockAlerts);
        Assert.Equal(2, secondStockAlert.GetProperty("estimatedQuantity").GetInt32());
    }

    [Fact]
    public async Task CreateRejectsEmptyVariantAndListSupportsFilteringAndPagination()
    {
        var badCreate = await _client.PostAsJsonAsync("/api/v1/shelves",
            new CreateShelfRequest("Invalid-Variant", Guid.Empty));
        Assert.Equal(HttpStatusCode.BadRequest, badCreate.StatusCode);

        var s1 = await CreateShelfAsync("Alpha-Bread", _variantAId, lowStockThreshold: 2);
        var s2 = await CreateShelfAsync("Beta-Cake", _variantBId, lowStockThreshold: 5);
        var s3 = await CreateShelfAsync("Gamma-Disabled", _variantAId, lowStockThreshold: 2);

        await _client.PatchAsJsonAsync($"/api/v1/shelves/{s3.ShelfId}/status",
            new UpdateShelfStatusRequest(ShelfStatus.Disabled));

        await _factory.InDatabaseAsync(async db =>
        {
            var now = UtcNow();
            var shelf1 = await db.Shelves.SingleAsync(x => x.Id == s1.ShelfId);
            shelf1.EstimatedQuantity = 1; // low stock, online
            shelf1.LastSeenAt = now.AddSeconds(-30);

            var shelf2 = await db.Shelves.SingleAsync(x => x.Id == s2.ShelfId);
            shelf2.EstimatedQuantity = 10; // healthy stock, offline
            shelf2.LastSeenAt = now.AddSeconds(-600);
            await db.SaveChangesAsync();
        });

        var page1 = await _client.GetFromJsonAsync<PagedResponse<ShelfSummaryResponse>>(
            "/api/v1/shelves?page=1&pageSize=2");
        Assert.Equal(3, page1!.TotalCount);
        Assert.Equal(2, page1.Items.Count);
        Assert.Equal("Alpha-Bread", page1.Items[0].Label);

        var lowStockOnline = await _client.GetFromJsonAsync<PagedResponse<ShelfSummaryResponse>>(
            "/api/v1/shelves?lowStockOnly=true&onlineOnly=true");
        var single = Assert.Single(lowStockOnline!.Items);
        Assert.Equal(s1.ShelfId, single.ShelfId);

        var searchByBarcode = await _client.GetFromJsonAsync<PagedResponse<ShelfSummaryResponse>>(
            $"/api/v1/shelves?search={BarcodeB}");
        var matched = Assert.Single(searchByBarcode!.Items);
        Assert.Equal(s2.ShelfId, matched.ShelfId);

        var disabledOnly = await _client.GetFromJsonAsync<PagedResponse<ShelfSummaryResponse>>(
            "/api/v1/shelves?status=Disabled");
        Assert.Equal(s3.ShelfId, Assert.Single(disabledOnly!.Items).ShelfId);
    }

    [Fact]
    public async Task TelemetryEndpointEnforcesRateLimitWhenConfigured()
    {
        await using var limitedFactory = new CatalogApiFactory
        {
            TimeProviderOverride = _time,
            ShelfTelemetryRateLimitPerMinute = 2
        };
        using var adminClient = limitedFactory.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", limitedFactory.CreateToken("Admin"));
        await limitedFactory.InDatabaseAsync(async db => await db.Database.EnsureCreatedAsync());

        var createResp = await adminClient.PostAsJsonAsync("/api/v1/shelves", new CreateShelfRequest("Rate-Limited"));
        var shelf = (await createResp.Content.ReadFromJsonAsync<ShelfRegistrationResponse>())!;

        using var deviceClient = limitedFactory.CreateClient();
        deviceClient.DefaultRequestHeaders.Add("X-Shelf-Token", shelf.HardwareToken);

        Assert.Equal(HttpStatusCode.OK, (await deviceClient.PatchAsJsonAsync($"/api/v1/shelves/{shelf.ShelfId}/telemetry",
            new UpdateShelfTelemetryRequest(BatteryPct: 90))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await deviceClient.PatchAsJsonAsync($"/api/v1/shelves/{shelf.ShelfId}/telemetry",
            new UpdateShelfTelemetryRequest(BatteryPct: 89))).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await deviceClient.PatchAsJsonAsync($"/api/v1/shelves/{shelf.ShelfId}/telemetry",
            new UpdateShelfTelemetryRequest(BatteryPct: 88))).StatusCode);
    }

    [Theory]
    [InlineData("page=0")]
    [InlineData("pageSize=0")]
    [InlineData("pageSize=201")]
    [InlineData("page=2147483647&pageSize=100")]
    public async Task InvalidShelfQueriesReturnBadRequest(string query)
    {
        var response = await _client.GetAsync($"/api/v1/shelves?{query}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task RegisterShelfBroadcastsShelfUpdatedAndRotateShelfTokenRevokesOldToken()
    {
        var updates = new System.Collections.Concurrent.ConcurrentQueue<ShelfSummaryResponse>();
        await using var staffHub = new HubConnectionBuilder()
            .WithUrl(new Uri(_factory.Server.BaseAddress, "/hubs/shelf"), options =>
            {
                options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
                options.AccessTokenProvider = () => Task.FromResult<string?>(_factory.CreateToken("Staff"));
            }).Build();
        staffHub.On<ShelfSummaryResponse>("ShelfUpdated", s => updates.Enqueue(s));
        await staffHub.StartAsync();
        await staffHub.InvokeAsync("JoinShelvesGroup");

        var createResp = await _client.PostAsJsonAsync("/api/v1/shelves", new CreateShelfRequest("Live-Reg-Shelf"));
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var created = (await createResp.Content.ReadFromJsonAsync<ShelfRegistrationResponse>())!;

        // Wait briefly for live ShelfUpdated emitted by RegisterShelfAsync
        var deadline = DateTime.UtcNow.AddSeconds(5);
        ShelfSummaryResponse? received = null;
        while (DateTime.UtcNow < deadline && received is null)
        {
            while (updates.TryDequeue(out var item))
            {
                if (item.ShelfId == created.ShelfId) { received = item; break; }
            }
            if (received is null) await Task.Delay(25);
        }
        Assert.NotNull(received);
        Assert.Equal("Live-Reg-Shelf", received.Label);

        // Staff cannot rotate shelf token
        using var staffClient = _factory.CreateClient();
        staffClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken("Staff"));
        Assert.Equal(HttpStatusCode.Forbidden,
            (await staffClient.PostAsync($"/api/v1/shelves/{created.ShelfId}/rotate-token", content: null)).StatusCode);

        // Admin rotates token -> no-store, old token fails immediately, new token works
        var rotateResp = await _client.PostAsync($"/api/v1/shelves/{created.ShelfId}/rotate-token", content: null);
        Assert.Equal(HttpStatusCode.OK, rotateResp.StatusCode);
        Assert.True(rotateResp.Headers.CacheControl?.NoStore);
        var rotated = (await rotateResp.Content.ReadFromJsonAsync<ShelfTokenRotationResponse>())!;
        Assert.Equal(created.ShelfId, rotated.ShelfId);
        Assert.Equal(64, rotated.HardwareToken.Length);
        Assert.NotEqual(created.HardwareToken, rotated.HardwareToken);

        using var oldDevice = _factory.CreateClient();
        oldDevice.DefaultRequestHeaders.Add("X-Shelf-Token", created.HardwareToken);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await oldDevice.PatchAsJsonAsync($"/api/v1/shelves/{created.ShelfId}/telemetry", new UpdateShelfTelemetryRequest(BatteryPct: 80))).StatusCode);

        using var newDevice = _factory.CreateClient();
        newDevice.DefaultRequestHeaders.Add("X-Shelf-Token", rotated.HardwareToken);
        Assert.Equal(HttpStatusCode.OK,
            (await newDevice.PatchAsJsonAsync($"/api/v1/shelves/{created.ShelfId}/telemetry", new UpdateShelfTelemetryRequest(BatteryPct: 80))).StatusCode);
    }

    [Fact]
    public async Task CorrelationServiceRetriesOnOptimisticConcurrencyConflictWithoutLostUpdate()
    {
        var raceInterceptor = new CorrelationRaceInterceptor();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        connection.CreateFunction("now", () => DateTime.UtcNow.ToString("O"));

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(raceInterceptor)
            .Options;

        var variantId = Guid.NewGuid();
        var shelfId = "RACE-SHELF";
        var pickupId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var cartMovementId = Guid.NewGuid();
        var now = UtcNow();

        await using (var setupDb = new TestSqliteDbContext(options))
        {
            await setupDb.Database.EnsureCreatedAsync();
            var cat = new Category { Id = Guid.NewGuid(), NameAr = "فئة", NameEn = "Cat" };
            var prod = new Product { Id = Guid.NewGuid(), CategoryId = cat.Id, NameAr = "صنف", NameEn = "Prod" };
            setupDb.Categories.Add(cat);
            setupDb.Products.Add(prod);
            setupDb.ProductVariants.Add(new ProductVariant { Id = variantId, ProductId = prod.Id, Barcode = "622999", WeightG = 500, PriceMinor = 1000 });
            setupDb.Carts.Add(new Cart { Id = "CART-RACE", TokenHash = "h" });
            setupDb.Sessions.Add(new Session { Id = sessionId, CartId = "CART-RACE", StartedAt = now, LastActivityAt = now });
            setupDb.CartMovements.Add(new CartMovement
            {
                Id = cartMovementId, SessionId = sessionId, Sequence = 1, DeviceBootId = Guid.NewGuid(),
                StartedAtUtc = now, EndedAtUtc = now
            });
            setupDb.Shelves.Add(new Shelf { Id = shelfId, TokenHash = "h", VariantId = variantId, CurrentWeightG = 1000, EstimatedQuantity = 2 });
            setupDb.ShelfMovements.Add(new ShelfMovement
            {
                Id = pickupId, EventId = Guid.NewGuid(), Sequence = 1, ShelfId = shelfId, VariantId = variantId,
                WeightBeforeG = 2000, WeightAfterG = 1000, WeightDeltaG = -1000,
                EstimatedQuantityDelta = -2, RemainingQuantity = 2,
                MovementType = ShelfMovementType.Pickup, ResolutionStatus = ShelfMovementStatus.Pending,
                PayloadHash = "p", OccurredAtUtc = now, CreatedAt = now
            });
            await setupDb.SaveChangesAsync();
        }

        // Arm the interceptor so a competing transaction reduces RemainingQuantity 2 -> 1 before the first save succeeds.
        raceInterceptor.ArmedForPickupId = pickupId;
        await using var db = new TestSqliteDbContext(options);
        var repo = new ShelfRepository(db);
        var service = new ShelfCorrelationService(
            repo,
            new NoOpShelfNotifications(),
            new ShelfCorrelationChannel(NullLogger<ShelfCorrelationChannel>.Instance),
            new ShelfWeightAnalyzer(Options.Create(new CartMovementOptions())),
            Options.Create(new ShelfOptions()),
            _time,
            NullLogger<ShelfCorrelationService>.Instance);

        await service.ProcessWorkItemAsync(new ShelfCorrelationWorkItem(
            sessionId, cartMovementId, new Dictionary<Guid, int> { [variantId] = 1 }));

        Assert.False(raceInterceptor.ArmedForPickupId.HasValue);
        await using var verifyDb = new TestSqliteDbContext(options);
        var updated = await verifyDb.ShelfMovements.Include(m => m.Matches).SingleAsync(m => m.Id == pickupId);
        // Competing update consumed 1 (2 -> 1), and retried correlation consumed the final 1 (1 -> 0).
        Assert.Equal(0, updated.RemainingQuantity);
        Assert.Equal(ShelfMovementStatus.MatchedToCart, updated.ResolutionStatus);
        var match = Assert.Single(updated.Matches);
        Assert.Equal(1, match.Quantity);
        Assert.Equal(sessionId, match.SessionId);
    }

    [Fact]
    public async Task WeightAnalyzerHandlesFullShelfCumulativeToleranceEmptyShelfAndRestockSmallBump()
    {
        // 1. Cumulative tolerance on 20 x 1000g units (3% = 30g/unit => 600g total > 499g single-unit cap).
        var fullShelf = await CreateShelfAsync("Full-Shelf", _variantBId);
        await _factory.InDatabaseAsync(async db =>
        {
            var s = await db.Shelves.SingleAsync(x => x.Id == fullShelf.ShelfId);
            s.CurrentWeightG = 20_550;
            s.EstimatedQuantity = 20;
            await db.SaveChangesAsync();
        });

        await using var fullHub = CreateHub(_factory, "/hubs/shelf");
        await fullHub.StartAsync();
        await fullHub.InvokeAsync<ShelfSummaryResponse>("JoinShelfGroup", fullShelf.ShelfId, fullShelf.HardwareToken);

        var foreignOnFull = await fullHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 1, 20_550, 20_750, true, UtcNow()));
        Assert.Equal("ForeignObject", foreignOnFull.Movement.MovementType);
        Assert.Equal("RequiresAttention", foreignOnFull.Movement.ResolutionStatus);

        var clearedFull = await fullHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 2, 20_750, 20_550, true, UtcNow()));
        Assert.Equal("Resolved", clearedFull.Movement.ResolutionStatus);
        Assert.Equal("ANOMALY_CLEARED", clearedFull.Movement.ReasonCode);
        Assert.Equal(0, clearedFull.Shelf.OpenAttentionCount);

        // 2. Restocking small weight bump (k = 0) produces EstimatedQuantityDelta == 0 instead of +/-1.
        await _client.PatchAsJsonAsync($"/api/v1/shelves/{fullShelf.ShelfId}/status",
            new UpdateShelfStatusRequest(ShelfStatus.Restocking));
        await fullHub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry",
            new UpdateShelfTelemetryRequest(CurrentWeightG: 4000));
        var restockBump = await fullHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 3, 4000, 4020, true, UtcNow()));
        Assert.Equal("Restock", restockBump.Movement.MovementType);
        Assert.Equal(0, restockBump.Movement.EstimatedQuantityDelta);
        Assert.Equal(4, restockBump.Shelf.EstimatedQuantity);

        // 3. Empty shelf (EstimatedQuantity == 0) must NOT auto-clear a light foreign object via telemetry.
        var emptyShelf = await CreateShelfAsync("Empty-Shelf", _variantBId);
        await using var emptyHub = CreateHub(_factory, "/hubs/shelf");
        await emptyHub.StartAsync();
        await emptyHub.InvokeAsync<ShelfSummaryResponse>("JoinShelfGroup", emptyShelf.ShelfId, emptyShelf.HardwareToken);

        var foreignOnEmpty = await emptyHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 1, 0, 25, true, UtcNow()));
        Assert.Equal("ForeignObject", foreignOnEmpty.Movement.MovementType);
        Assert.Equal(1, foreignOnEmpty.Shelf.OpenAttentionCount);

        var telemetryStillDrifted = await emptyHub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry",
            new UpdateShelfTelemetryRequest(CurrentWeightG: 25));
        Assert.True(telemetryStillDrifted.HasWeightDrift);

        var summaryStillOpen = (await _client.GetFromJsonAsync<ShelfSummaryResponse>($"/api/v1/shelves/{emptyShelf.ShelfId}"))!;
        Assert.Equal(1, summaryStillOpen.OpenAttentionCount);
        Assert.True(summaryStillOpen.HasWeightDrift);

        var telemetryReturnedToZero = await emptyHub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry",
            new UpdateShelfTelemetryRequest(CurrentWeightG: 0));
        Assert.False(telemetryReturnedToZero.HasWeightDrift);

        var summaryCleared = (await _client.GetFromJsonAsync<ShelfSummaryResponse>($"/api/v1/shelves/{emptyShelf.ShelfId}"))!;
        Assert.Equal(0, summaryCleared.OpenAttentionCount);
        Assert.False(summaryCleared.HasWeightDrift);
    }

    [Fact]
    public async Task ActiveTelemetryWeightDriftFlagsShelfEmitsSingleAlertAndClearsOnReconcile()
    {
        var shelf = await CreateShelfAsync("Drift-Shelf", _variantBId);
        await using var shelfHub = CreateHub(_factory, "/hubs/shelf");
        await using var adminHub = CreateHub(_factory, "/hubs/shelf", "Admin");
        var shelfUpdates = Listen<ShelfSummaryResponse>(adminHub, "ShelfUpdated");
        var anomalyAlerts = Listen<JsonElement>(adminHub, "ShelfAnomalyDetected");

        await shelfHub.StartAsync();
        await adminHub.StartAsync();
        await adminHub.InvokeAsync("JoinShelvesGroup");
        await shelfHub.InvokeAsync<ShelfSummaryResponse>("JoinShelfGroup", shelf.ShelfId, shelf.HardwareToken);

        var initial = await shelfHub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry",
            new UpdateShelfTelemetryRequest(CurrentWeightG: 5000));
        Assert.Equal(5, initial.EstimatedQuantity);
        Assert.False(initial.HasWeightDrift);
        await ReadAsync(shelfUpdates);

        // Weight drops from 5000g to 1000g while EstimatedQuantity stays 5 -> flags drift and emits 1 alert.
        var drifted = await shelfHub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry",
            new UpdateShelfTelemetryRequest(CurrentWeightG: 1000));
        Assert.Equal(5, drifted.EstimatedQuantity);
        Assert.Equal(1000, drifted.CurrentWeightG);
        Assert.True(drifted.HasWeightDrift);

        var driftedSummary = await ReadAsync(shelfUpdates);
        Assert.True(driftedSummary.HasWeightDrift);

        var alert = await ReadAsync(anomalyAlerts);
        Assert.Equal(shelf.ShelfId, alert.GetProperty("shelfId").GetString());
        Assert.Equal("TELEMETRY_WEIGHT_DRIFT", alert.GetProperty("reasonCode").GetString());
        Assert.Equal(-4000, alert.GetProperty("weightDeltaG").GetInt32());

        // Repeated drifted telemetry does not spam ShelfAnomalyDetected.
        var repeated = await shelfHub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry",
            new UpdateShelfTelemetryRequest(CurrentWeightG: 1000));
        Assert.True(repeated.HasWeightDrift);
        await ReadAsync(shelfUpdates);
        Assert.False(anomalyAlerts.Reader.TryRead(out _));

        // Reconciling recalculates EstimatedQuantity and clears HasWeightDrift.
        var reconcileResp = await _client.PostAsync($"/api/v1/shelves/{shelf.ShelfId}/reconcile", null);
        Assert.Equal(HttpStatusCode.OK, reconcileResp.StatusCode);
        var reconciled = (await reconcileResp.Content.ReadFromJsonAsync<ShelfSummaryResponse>())!;
        Assert.Equal(1, reconciled.EstimatedQuantity);
        Assert.False(reconciled.HasWeightDrift);
    }

    [Fact]
    public async Task ExpireOverduePickupsBroadcastsShelfAndMovementUpdatesWithMatches()
    {
        var shelf = await CreateShelfAsync("Expire-Broadcast-Shelf", _variantBId);
        var cart = await CreateCartAsync();

        await using var shelfHub = CreateHub(_factory, "/hubs/shelf");
        await using var cartHub = CreateHub(_factory, "/hubs/cart");
        await using var adminHub = CreateHub(_factory, "/hubs/shelf", "Admin");
        var shelfUpdates = Listen<ShelfSummaryResponse>(adminHub, "ShelfUpdated");
        var movementUpdates = Listen<ShelfMovementResponse>(adminHub, "ShelfMovementUpdated");

        await shelfHub.StartAsync();
        await cartHub.StartAsync();
        await adminHub.StartAsync();
        await adminHub.InvokeAsync("JoinShelvesGroup");

        await shelfHub.InvokeAsync<ShelfSummaryResponse>("JoinShelfGroup", shelf.ShelfId, shelf.HardwareToken);
        await cartHub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", cart.CartId, cart.HardwareToken);

        await shelfHub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry",
            new UpdateShelfTelemetryRequest(CurrentWeightG: 5000));
        await ReadAsync(shelfUpdates);

        var pickup = await shelfHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 1, 5000, 3000, true, UtcNow()));
        await ReadAsync(shelfUpdates);
        await ReadAsync(movementUpdates);

        var session = await cartHub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());
        var enter = await cartHub.InvokeAsync<CartMovementResult>("ReportCartMovement", session.SessionId,
            new CartMovementRequest(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), UtcNow(), UtcNow(),
                [new(CartItemAction.Enter, BarcodeB, CartItemSource.Vision, 0.97f)],
                new BasketWeightDto(0, 1000, true)));
        Assert.Equal("Accepted", enter.Movement.Status);
        await ReadAsync(shelfUpdates);
        await ReadAsync(movementUpdates);

        _time.Advance(TimeSpan.FromSeconds(86_500));
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var expiredCount = await scope.ServiceProvider.GetRequiredService<IShelfService>().ExpireOverduePickupsAsync();
            Assert.Equal(1, expiredCount);
        }

        var updatedShelf = await ReadAsync(shelfUpdates);
        Assert.Equal(shelf.ShelfId, updatedShelf.ShelfId);
        Assert.Equal(0, updatedShelf.PendingPickupCount);
        Assert.Equal(0, updatedShelf.OverduePickupCount);

        var updatedMovement = await ReadAsync(movementUpdates);
        Assert.Equal(pickup.Movement.Id, updatedMovement.Id);
        Assert.Equal("Resolved", updatedMovement.ResolutionStatus);
        Assert.Equal("OVERDUE_EXPIRED", updatedMovement.ReasonCode);
        Assert.Equal(0, updatedMovement.RemainingQuantity);
        var match = Assert.Single(updatedMovement.Matches!);
        Assert.Equal(session.SessionId, match.SessionId);
        Assert.Equal(enter.Movement.MovementId, match.CartMovementId);
        Assert.Equal(1, match.Quantity);
    }

    [Fact]
    public async Task BackgroundCorrelationWorkerMatchesPickupAsynchronouslyAfterCartMovement()
    {
        await using var asyncFactory = new CatalogApiFactory
        {
            TimeProviderOverride = _time,
            EnableAsyncShelfCorrelation = true
        };
        using var client = asyncFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", asyncFactory.CreateToken("Admin"));

        Guid variantId = default;
        await asyncFactory.InDatabaseAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            var cat = new Category { Id = Guid.NewGuid(), NameAr = "مشروبات", NameEn = "Drinks" };
            var prod = new Product { Id = Guid.NewGuid(), CategoryId = cat.Id, NameAr = "مياه", NameEn = "Water" };
            variantId = Guid.NewGuid();
            db.Categories.Add(cat);
            db.Products.Add(prod);
            db.ProductVariants.Add(new ProductVariant { Id = variantId, ProductId = prod.Id, Barcode = "62288888", WeightG = 500, PriceMinor = 500 });
            await db.SaveChangesAsync();
        });

        var cart = (await (await client.PostAsJsonAsync("/api/v1/carts", new CreateCartRequest("pi-bg")))
            .Content.ReadFromJsonAsync<CartRegistrationResponse>())!;
        var shelf = (await (await client.PostAsJsonAsync("/api/v1/shelves", new CreateShelfRequest("BG-Shelf", variantId)))
            .Content.ReadFromJsonAsync<ShelfRegistrationResponse>())!;

        await using var shelfHub = CreateHub(asyncFactory, "/hubs/shelf");
        await using var cartHub = CreateHub(asyncFactory, "/hubs/cart");
        await using var adminHub = CreateHub(asyncFactory, "/hubs/shelf", "Admin");
        var movementUpdates = Listen<ShelfMovementResponse>(adminHub, "ShelfMovementUpdated");

        await shelfHub.StartAsync();
        await cartHub.StartAsync();
        await adminHub.StartAsync();
        await adminHub.InvokeAsync("JoinShelvesGroup");

        await shelfHub.InvokeAsync<ShelfSummaryResponse>("JoinShelfGroup", shelf.ShelfId, shelf.HardwareToken);
        await cartHub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", cart.CartId, cart.HardwareToken);
        await shelfHub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry", new UpdateShelfTelemetryRequest(CurrentWeightG: 2000));

        var pickup = await shelfHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 1, 2000, 1500, true, UtcNow()));
        await ReadAsync(movementUpdates); // drain initial Pickup broadcast

        var session = await cartHub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());
        var enter = await cartHub.InvokeAsync<CartMovementResult>("ReportCartMovement", session.SessionId,
            new CartMovementRequest(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), UtcNow(), UtcNow(),
                [new(CartItemAction.Enter, "62288888", CartItemSource.Vision, 0.96f)],
                new BasketWeightDto(0, 500, true)));
        Assert.Equal("Accepted", enter.Movement.Status);

        // Background worker processes the queued correlation and broadcasts the updated movement.
        var matchedNotification = await ReadAsync(movementUpdates);
        Assert.Equal(pickup.Movement.Id, matchedNotification.Id);
        Assert.Equal("MatchedToCart", matchedNotification.ResolutionStatus);
        Assert.Equal(0, matchedNotification.RemainingQuantity);
        Assert.Single(matchedNotification.Matches!);
    }

    [Fact]
    public async Task CartAuditCommitDoesNotCorrelateWithOtherOpenShelfPickups()
    {
        var shelf = await CreateShelfAsync("Audit-Guard-Shelf", _variantAId);
        var cart = await CreateCartAsync();

        await using var shelfHub = CreateHub(_factory, "/hubs/shelf");
        await using var cartHub = CreateHub(_factory, "/hubs/cart");
        await shelfHub.StartAsync();
        await cartHub.StartAsync();

        await shelfHub.InvokeAsync<ShelfSummaryResponse>("JoinShelfGroup", shelf.ShelfId, shelf.HardwareToken);
        await cartHub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", cart.CartId, cart.HardwareToken);
        await shelfHub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry",
            new UpdateShelfTelemetryRequest(CurrentWeightG: 5000));

        var session = await cartHub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());
        var bootId = Guid.NewGuid();

        var staffReq = await cartHub.InvokeAsync<CartMovementResult>("RequestStaff", session.SessionId,
            new CartAuditCommand(Guid.NewGuid(), Guid.NewGuid(), 1, bootId, session.Version));

        var startResp = await _client.PostAsJsonAsync($"/api/v1/sessions/{session.SessionId}/audit/start",
            new CartAuditCommand(Guid.NewGuid(), Guid.NewGuid(), 2, bootId, staffReq.Session.Version));
        Assert.Equal(HttpStatusCode.OK, startResp.StatusCode);
        var started = (await startResp.Content.ReadFromJsonAsync<CartMovementResult>())!;
        var auditId = started.Session.Audit!.Id;

        var auditNow = DateTime.UtcNow;
        var auditScan = await cartHub.InvokeAsync<CartMovementResult>("ReportCartMovement", session.SessionId,
            new CartMovementRequest(Guid.NewGuid(), Guid.NewGuid(), 3, bootId, auditNow, auditNow,
                [new(CartItemAction.Scan, BarcodeA, CartItemSource.Scanner)],
                new BasketWeightDto(0, 500, true))
            { AuditId = auditId });
        Assert.Equal("Accepted", auditScan.Movement.Status);

        // Fresh pickup from the shelf while another cart's audit is about to commit.
        var openPickup = await shelfHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 1, 5000, 4500, true, UtcNow()));
        Assert.Equal("Pending", openPickup.Movement.ResolutionStatus);
        Assert.Equal(1, openPickup.Movement.RemainingQuantity);

        var commitResp = await _client.PostAsJsonAsync($"/api/v1/sessions/{session.SessionId}/audit/commit",
            new CartAuditCommand(Guid.NewGuid(), Guid.NewGuid(), 4, bootId, auditScan.Session.Version)
            { AuditId = auditId });
        Assert.Equal(HttpStatusCode.OK, commitResp.StatusCode);
        var committed = (await commitResp.Content.ReadFromJsonAsync<CartMovementResult>())!;
        Assert.Equal(BasketState.Verified, committed.Session.BasketState);
        Assert.Single(committed.Session.Items);

        var movements = await _client.GetFromJsonAsync<List<ShelfMovementResponse>>(
            $"/api/v1/shelves/{shelf.ShelfId}/movements");
        var tracked = Assert.Single(movements!);
        Assert.Equal(openPickup.Movement.Id, tracked.Id);
        Assert.Equal("Pending", tracked.ResolutionStatus);
        Assert.Equal(1, tracked.RemainingQuantity);
        Assert.False(tracked.IsMatched);
        Assert.Null(tracked.MatchedSessionId);
        Assert.Null(tracked.MatchedCartMovementId);
        Assert.Null(tracked.Matches);

        var summary = (await _client.GetFromJsonAsync<ShelfSummaryResponse>($"/api/v1/shelves/{shelf.ShelfId}"))!;
        Assert.Equal(1, summary.PendingPickupCount);
    }

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    private async Task<ShelfRegistrationResponse> CreateShelfAsync(string label, Guid variantId, int lowStockThreshold = 2)
    {
        var resp = await _client.PostAsJsonAsync("/api/v1/shelves",
            new CreateShelfRequest(label, variantId, lowStockThreshold));
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        return (await resp.Content.ReadFromJsonAsync<ShelfRegistrationResponse>())!;
    }

    private async Task<CartRegistrationResponse> CreateCartAsync()
    {
        var resp = await _client.PostAsJsonAsync("/api/v1/carts", new CreateCartRequest("pi-v1"));
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        return (await resp.Content.ReadFromJsonAsync<CartRegistrationResponse>())!;
    }

    private static HubConnection CreateHub(CatalogApiFactory factory, string path, string? role = null) => new HubConnectionBuilder()
        .WithUrl($"http://localhost{path}", options =>
        {
            options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
            options.Transports = HttpTransportType.LongPolling;
            if (role is not null) options.AccessTokenProvider = () => Task.FromResult<string?>(factory.CreateToken(role));
        }).Build();

    private static Channel<T> Listen<T>(HubConnection hub, string eventName)
    {
        var channel = Channel.CreateUnbounded<T>();
        hub.On<T>(eventName, item => channel.Writer.TryWrite(item));
        return channel;
    }

    private static async Task<T> ReadAsync<T>(Channel<T> channel)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await channel.Reader.ReadAsync(timeout.Token);
    }

    private sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class TestSqliteDbContext(DbContextOptions<AppDbContext> options) : AppDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Cart>().Ignore("Version");
            modelBuilder.Entity<Shelf>().Ignore("Version");
            modelBuilder.Entity<ShelfMovement>().Ignore("Version");
            modelBuilder.Entity<ShelfMovement>().Property(m => m.RemainingQuantity).IsConcurrencyToken();
            modelBuilder.Entity<ShelfMovement>().Property(m => m.ResolutionStatus).IsConcurrencyToken();
            modelBuilder.Entity<Session>().Ignore("Version");
        }
    }

    private sealed class CorrelationRaceInterceptor : SaveChangesInterceptor
    {
        public Guid? ArmedForPickupId { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (ArmedForPickupId.HasValue && eventData.Context is not null)
            {
                var targetId = ArmedForPickupId.Value;
                var modified = eventData.Context.ChangeTracker.Entries<ShelfMovement>()
                    .Any(e => e.State == EntityState.Modified && e.Entity.Id == targetId);
                if (modified)
                {
                    ArmedForPickupId = null;
                    await eventData.Context.Database.ExecuteSqlInterpolatedAsync(
                        $"UPDATE shelf_movements SET remaining_quantity = 1 WHERE id = {targetId}", cancellationToken);
                }
            }
            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class NoOpShelfNotifications : IShelfNotificationService
    {
        public Task NotifyShelfUpdatedAsync(ShelfSummaryResponse shelf, CancellationToken ct = default) => Task.CompletedTask;
        public Task NotifyShelfMovementUpdatedAsync(ShelfMovementResponse movement, CancellationToken ct = default) => Task.CompletedTask;
        public Task NotifyLowShelfStockAsync(string shelfId, string? label, Guid variantId, int estimatedQuantity, int threshold, CancellationToken ct = default) => Task.CompletedTask;
        public Task NotifyShelfAnomalyAsync(string shelfId, string? label, string movementType, int weightDeltaG, string? reasonCode, CancellationToken ct = default) => Task.CompletedTask;
        public Task NotifyLowShelfBatteryAsync(string shelfId, short batteryPct, CancellationToken ct = default) => Task.CompletedTask;
    }
}
