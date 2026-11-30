using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using SARE.Application.Common.Security;
using SARE.Application.DTOs.Shelves;
using SARE.Domain.Catalog;
using SARE.Domain.Enums;

namespace SARE.Api.Tests;

public sealed class ShelfHubAndMovementTests : IAsyncLifetime
{
    private readonly MutableTimeProvider _time = new(new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero));
    private readonly CatalogApiFactory _factory;
    private HttpClient _client = null!;
    private Guid _variantId;
    private ShelfRegistrationResponse _shelf = null!;

    public ShelfHubAndMovementTests()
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
            var category = new Category { Id = Guid.NewGuid(), NameAr = "ألبان", NameEn = "Dairy" };
            var product = new Product { Id = Guid.NewGuid(), CategoryId = category.Id, NameAr = "لبن 1 لتر", NameEn = "Milk 1L" };
            _variantId = Guid.NewGuid();
            db.Categories.Add(category);
            db.Products.Add(product);
            db.ProductVariants.Add(new ProductVariant
            {
                Id = _variantId, ProductId = product.Id, Barcode = "6220000001000", WeightG = 1000, PriceMinor = 4500
            });
            await db.SaveChangesAsync();
        });

        var create = await _client.PostAsJsonAsync("/api/v1/admin/shelves",
            new CreateShelfRequest("Dairy-Top", _variantId, 2, "esp-v1"));
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        _shelf = (await create.Content.ReadFromJsonAsync<ShelfRegistrationResponse>())!;
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task JoinValidatesTokenAndRecoversNextSequenceAfterReconnect()
    {
        await using var hub = CreateHub();
        await hub.StartAsync();

        var bad = await Assert.ThrowsAsync<HubException>(() =>
            hub.InvokeAsync<ShelfSummaryResponse>("JoinShelfGroup", _shelf.ShelfId, "wrong-token"));
        Assert.Contains("INVALID_SHELF_TOKEN", bad.Message);

        var joined = await JoinAsync(hub);
        Assert.Equal(0, joined.LastMovementSequence);
        Assert.Equal(1, joined.NextSequence);

        await hub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry",
            new UpdateShelfTelemetryRequest(CurrentWeightG: 5000, BatteryPct: 85));
        var move = await hub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), joined.NextSequence, 5000, 4000, true, UtcNow()));
        Assert.Equal(2, move.NextSequence);

        // Simulate ESP32 reboot/reconnect and verify NextSequence synchronization avoids SEQUENCE_GAP.
        await using var rebooted = CreateHub();
        await rebooted.StartAsync();
        var recovered = await JoinAsync(rebooted);
        Assert.Equal(1, recovered.LastMovementSequence);
        Assert.Equal(2, recovered.NextSequence);

        var gap = await Assert.ThrowsAsync<HubException>(() => rebooted.InvokeAsync<ShelfMovementResult>(
            "ReportShelfMovement", new ReportShelfMovementRequest(Guid.NewGuid(), 1, 4000, 3000, true, UtcNow())));
        Assert.Contains("SEQUENCE_GAP", gap.Message);

        var next = await rebooted.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), recovered.NextSequence, 4000, 3000, true, UtcNow()));
        Assert.Equal(3, next.NextSequence);
    }

    [Fact]
    public async Task TelemetrySupportsHubAndHttpAndEmitsLowBatteryAlert()
    {
        await using var hub = CreateHub();
        await using var admin = CreateHub("Staff");
        var batteryAlerts = Listen<JsonElement>(admin, "LowShelfBatteryWarning");
        await hub.StartAsync();
        await admin.StartAsync();
        await admin.InvokeAsync("JoinShelvesGroup");
        await JoinAsync(hub);

        var normal = await hub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry",
            new UpdateShelfTelemetryRequest(CurrentWeightG: 4000, BatteryPct: 80, SwVersion: "esp-v2"));
        Assert.Equal(300, normal.NextReportIntervalSeconds);
        Assert.Equal(4, normal.EstimatedQuantity);

        using var deviceHttp = _factory.CreateClient();
        var unauthorized = await deviceHttp.PatchAsJsonAsync($"/api/shelves/{_shelf.ShelfId}/telemetry",
            new UpdateShelfTelemetryRequest(BatteryPct: 9));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        deviceHttp.DefaultRequestHeaders.Add("X-Shelf-Token", _shelf.HardwareToken);
        var lowResp = await deviceHttp.PatchAsJsonAsync($"/api/shelves/{_shelf.ShelfId}/telemetry",
            new UpdateShelfTelemetryRequest(BatteryPct: 9));
        Assert.Equal(HttpStatusCode.OK, lowResp.StatusCode);
        var low = (await lowResp.Content.ReadFromJsonAsync<ShelfTelemetryResponse>())!;
        Assert.Equal(60, low.NextReportIntervalSeconds);
        Assert.Equal((short)9, low.BatteryPct);

        var alert = await ReadAsync(batteryAlerts);
        Assert.Equal(_shelf.ShelfId, alert.GetProperty("shelfId").GetString());
        Assert.Equal(9, alert.GetProperty("batteryPct").GetInt32());
    }

    [Fact]
    public async Task PickupReturnAndLowStockWorkAndRespectMatchedToCart()
    {
        await using var hub = CreateHub();
        await using var admin = CreateHub("Admin");
        var lowStockAlerts = Listen<JsonElement>(admin, "LowShelfStockWarning");
        await hub.StartAsync();
        await admin.StartAsync();
        await admin.InvokeAsync("JoinShelvesGroup");
        await JoinAsync(hub);

        await hub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry",
            new UpdateShelfTelemetryRequest(CurrentWeightG: 5000, BatteryPct: 90));

        // 2-unit pickup within ±10g tolerance (2 * 5g = 10g < 500g cap).
        var p1 = await hub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 1, 5000, 3008, true, UtcNow()));
        Assert.Equal("Pickup", p1.Movement.MovementType);
        Assert.Equal("Pending", p1.Movement.ResolutionStatus);
        Assert.Equal(-2, p1.Movement.EstimatedQuantityDelta);
        Assert.Equal(2, p1.Movement.RemainingQuantity);
        Assert.Equal(3, p1.Shelf.EstimatedQuantity);
        Assert.Equal(2, p1.Shelf.PendingPickupCount);

        // Partial 1-unit return leaves 1 remaining in Pending.
        var r1 = await hub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 2, 3008, 4005, true, UtcNow()));
        Assert.Equal("Return", r1.Movement.MovementType);
        Assert.Equal("Resolved", r1.Movement.ResolutionStatus);
        Assert.Equal(1, r1.Movement.EstimatedQuantityDelta);
        Assert.Equal(4, r1.Shelf.EstimatedQuantity);
        Assert.Equal(1, r1.Shelf.PendingPickupCount);

        // Second 1-unit return closes the remaining Pending unit -> ReturnedToShelf.
        var r2 = await hub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 3, 4005, 5002, true, UtcNow()));
        Assert.Equal(0, r2.Shelf.PendingPickupCount);
        var movements = await _client.GetFromJsonAsync<List<ShelfMovementResponse>>(
            $"/api/v1/admin/shelves/{_shelf.ShelfId}/movements");
        var closedPickup = movements!.Single(m => m.Id == p1.Movement.Id);
        Assert.Equal("ReturnedToShelf", closedPickup.ResolutionStatus);
        Assert.Equal(r2.Movement.Id, closedPickup.CancelledByShelfMovementId);

        // Seed an already MatchedToCart pickup and verify a new Return does NOT alter it.
        var matchedPickupId = Guid.NewGuid();
        var fakeSessionId = Guid.NewGuid();
        await _factory.InDatabaseAsync(async db =>
        {
            db.Carts.Add(new Domain.Cart.Cart { Id = "C-MATCH", TokenHash = "h" });
            db.Sessions.Add(new Domain.Cart.Session { Id = fakeSessionId, CartId = "C-MATCH", StartedAt = UtcNow(), LastActivityAt = UtcNow() });
            db.ShelfMovements.Add(new Domain.Cart.ShelfMovement
            {
                Id = matchedPickupId, EventId = Guid.NewGuid(), Sequence = 4, ShelfId = _shelf.ShelfId,
                VariantId = _variantId, WeightBeforeG = 5002, WeightAfterG = 4002, WeightDeltaG = -1000,
                EstimatedQuantityDelta = -1, RemainingQuantity = 0, MovementType = ShelfMovementType.Pickup,
                ResolutionStatus = ShelfMovementStatus.MatchedToCart, IsMatched = true,
                MatchedSessionId = fakeSessionId, PayloadHash = "seed", OccurredAtUtc = UtcNow(),
                CreatedAt = UtcNow(), ResolvedAtUtc = UtcNow()
            });
            var s = await db.Shelves.SingleAsync(x => x.Id == _shelf.ShelfId);
            s.LastMovementSequence = 4;
            s.EstimatedQuantity = 4;
            s.CurrentWeightG = 4002;
            await db.SaveChangesAsync();
        });

        var r3 = await hub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 5, 4002, 5002, true, UtcNow()));
        Assert.Equal("Resolved", r3.Movement.ResolutionStatus);
        await _factory.InDatabaseAsync(async db =>
        {
            var preserved = await db.ShelfMovements.SingleAsync(m => m.Id == matchedPickupId);
            Assert.Equal(ShelfMovementStatus.MatchedToCart, preserved.ResolutionStatus);
            Assert.Null(preserved.CancelledByShelfMovementId);
        });

        // Pick 3 units to drop from 5 -> 2 (LowStockThreshold = 2) and verify LowShelfStockWarning.
        var drop = await hub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 6, 5002, 2002, true, UtcNow()));
        Assert.True(drop.Shelf.IsLowStock);
        var stockAlert = await ReadAsync(lowStockAlerts);
        Assert.Equal(2, stockAlert.GetProperty("estimatedQuantity").GetInt32());
    }

    [Fact]
    public async Task ForeignObjectAndAnomalyAutoClearAndManualReconcileWorkCorrectly()
    {
        await using var hub = CreateHub();
        await using var admin = CreateHub("Admin");
        var anomalyAlerts = Listen<JsonElement>(admin, "ShelfAnomalyDetected");
        await hub.StartAsync();
        await admin.StartAsync();
        await admin.InvokeAsync("JoinShelvesGroup");
        await JoinAsync(hub);

        await hub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry",
            new UpdateShelfTelemetryRequest(CurrentWeightG: 4000));

        // +500g foreign object on a 1000g shelf -> ForeignObject, RequiresAttention, quantity stays 4.
        var foreign = await hub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 1, 4000, 4500, true, UtcNow()));
        Assert.Equal("ForeignObject", foreign.Movement.MovementType);
        Assert.Equal("RequiresAttention", foreign.Movement.ResolutionStatus);
        Assert.Equal(4, foreign.Shelf.EstimatedQuantity);
        Assert.Equal(1, foreign.Shelf.OpenAttentionCount);
        var alert = await ReadAsync(anomalyAlerts);
        Assert.Equal("FOREIGN_OBJECT", alert.GetProperty("reasonCode").GetString());

        // Removing the foreign object restores 4000g -> auto-clears open RequiresAttention!
        var cleared = await hub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 2, 4500, 4000, true, UtcNow()));
        Assert.Equal("Resolved", cleared.Movement.ResolutionStatus);
        Assert.Equal("ANOMALY_CLEARED", cleared.Movement.ReasonCode);
        Assert.Equal(0, cleared.Shelf.OpenAttentionCount);

        // Now trigger an Anomaly (-300g mismatch), then resolve via manual reconcile endpoint.
        var anomaly = await hub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 3, 4000, 3700, true, UtcNow()));
        Assert.Equal("Anomaly", anomaly.Movement.MovementType);
        Assert.Equal("RequiresAttention", anomaly.Movement.ResolutionStatus);
        Assert.Equal(1, anomaly.Shelf.OpenAttentionCount);

        // Staff restock -> switch back to Active OR explicit reconcile clears RequiresAttention.
        var restockStatus = await _client.PatchAsJsonAsync($"/api/v1/admin/shelves/{_shelf.ShelfId}/status",
            new UpdateShelfStatusRequest(ShelfStatus.Restocking));
        Assert.Equal(HttpStatusCode.OK, restockStatus.StatusCode);
        await hub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 4, 3700, 6000, true, UtcNow()));
        var backActive = await _client.PatchAsJsonAsync($"/api/v1/admin/shelves/{_shelf.ShelfId}/status",
            new UpdateShelfStatusRequest(ShelfStatus.Active));
        var summaryAfterRestock = (await backActive.Content.ReadFromJsonAsync<ShelfSummaryResponse>())!;
        Assert.Equal(6, summaryAfterRestock.EstimatedQuantity);
        Assert.Equal(0, summaryAfterRestock.OpenAttentionCount);

        // Also test explicit /reconcile endpoint on a fresh ForeignObject.
        await hub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 5, 6000, 6350, true, UtcNow()));
        var reconciled = await _client.PostAsync($"/api/v1/admin/shelves/{_shelf.ShelfId}/reconcile", null);
        Assert.Equal(HttpStatusCode.OK, reconciled.StatusCode);
        var summaryAfterReconcile = (await reconciled.Content.ReadFromJsonAsync<ShelfSummaryResponse>())!;
        Assert.Equal(0, summaryAfterReconcile.OpenAttentionCount);
    }

    [Fact]
    public async Task ReplayReturnsSavedResultWithoutRebroadcastingAndOverdueFlipsAfterWindow()
    {
        await using var hub = CreateHub();
        await using var admin = CreateHub("Admin");
        var shelfUpdates = Listen<ShelfSummaryResponse>(admin, "ShelfUpdated");
        await hub.StartAsync();
        await admin.StartAsync();
        await admin.InvokeAsync("JoinShelvesGroup");
        await JoinAsync(hub);

        await hub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry",
            new UpdateShelfTelemetryRequest(CurrentWeightG: 3000));
        await ReadAsync(shelfUpdates);

        var eventId = Guid.NewGuid();
        var request = new ReportShelfMovementRequest(eventId, 1, 3000, 2000, true, UtcNow());
        var first = await hub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement", request);
        await ReadAsync(shelfUpdates);
        Assert.False(first.Movement.IsOverdue);

        // Exact retry returns saved result without broadcasting again.
        var replay = await hub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement", request);
        Assert.Equal(first.Movement.Id, replay.Movement.Id);
        Assert.False(shelfUpdates.Reader.TryRead(out _));

        // Same eventId with altered payload is rejected with EVENT_ID_REUSED.
        var reused = await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync<ShelfMovementResult>(
            "ReportShelfMovement", request with { WeightAfterG = 1000 }));
        Assert.Contains("EVENT_ID_REUSED", reused.Message);

        // Advance time past 180s -> movement becomes IsOverdue = true and overdueOnly=true returns it.
        _time.Advance(TimeSpan.FromSeconds(181));
        var overdueList = await _client.GetFromJsonAsync<List<ShelfMovementResponse>>(
            $"/api/v1/admin/shelves/{_shelf.ShelfId}/movements?overdueOnly=true");
        var overdue = Assert.Single(overdueList!);
        Assert.True(overdue.IsOverdue);
        var summary = (await _client.GetFromJsonAsync<ShelfSummaryResponse>($"/api/v1/admin/shelves/{_shelf.ShelfId}"))!;
        Assert.Equal(1, summary.OverduePickupCount);
    }

    [Fact]
    public async Task HubCommandsEnforceJoinLeaveSwitchNullRequestsAndTokenRotation()
    {
        await using var hub = CreateHub();
        await hub.StartAsync();

        // Commands before joining fail with SHELF_NOT_JOINED.
        var notJoinedTelemetry = await Assert.ThrowsAsync<HubException>(() =>
            hub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry", new UpdateShelfTelemetryRequest(BatteryPct: 90)));
        Assert.Contains("SHELF_NOT_JOINED", notJoinedTelemetry.Message);
        var notJoinedMove = await Assert.ThrowsAsync<HubException>(() =>
            hub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
                new ReportShelfMovementRequest(Guid.NewGuid(), 1, 1000, 0, true, UtcNow())));
        Assert.Contains("SHELF_NOT_JOINED", notJoinedMove.Message);

        // Null requests fail with VALIDATION_FAILED.
        await using var admin = CreateHub("Admin");
        await admin.StartAsync();
        await admin.InvokeAsync("SetShelfRegistrationOpen", true);
        var nullReg = await Assert.ThrowsAsync<HubException>(() =>
            hub.InvokeAsync<ShelfRegistrationResponse>("RegisterShelf", (CreateShelfRequest?)null));
        Assert.Contains("VALIDATION_FAILED", nullReg.Message);
        await admin.InvokeAsync("SetShelfRegistrationOpen", false);

        // Safe no-op on empty LeaveShelfGroup, then join and verify null command errors.
        await hub.InvokeAsync("LeaveShelfGroup", "");
        await JoinAsync(hub);
        var nullTel = await Assert.ThrowsAsync<HubException>(() =>
            hub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry", (UpdateShelfTelemetryRequest?)null));
        Assert.Contains("VALIDATION_FAILED", nullTel.Message);
        var nullMove = await Assert.ThrowsAsync<HubException>(() =>
            hub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement", (ReportShelfMovementRequest?)null));
        Assert.Contains("VALIDATION_FAILED", nullMove.Message);

        // Switching to another shelf unsubscribes from the first, and leaving revokes access.
        var secondResp = await _client.PostAsJsonAsync("/api/v1/admin/shelves",
            new CreateShelfRequest("Second-Shelf", _variantId));
        Assert.Equal(HttpStatusCode.Created, secondResp.StatusCode);
        var second = (await secondResp.Content.ReadFromJsonAsync<ShelfRegistrationResponse>())!;

        var switched = await hub.InvokeAsync<ShelfSummaryResponse>("JoinShelfGroup", second.ShelfId, second.HardwareToken);
        Assert.Equal(second.ShelfId, switched.ShelfId);
        await hub.InvokeAsync("LeaveShelfGroup", second.ShelfId);
        var afterLeave = await Assert.ThrowsAsync<HubException>(() =>
            hub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry", new UpdateShelfTelemetryRequest(BatteryPct: 70)));
        Assert.Contains("SHELF_NOT_JOINED", afterLeave.Message);

        // Token rotation in DB revokes commands on an existing joined connection.
        await JoinAsync(hub);
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.Shelves.SingleAsync(s => s.Id == _shelf.ShelfId)).TokenHash = TokenHasher.HashToken("rotated-token");
            await db.SaveChangesAsync();
        });
        var revoked = await Assert.ThrowsAsync<HubException>(() =>
            hub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry", new UpdateShelfTelemetryRequest(BatteryPct: 60)));
        Assert.Contains("INVALID_SHELF_TOKEN", revoked.Message);
    }

    [Fact]
    public async Task MovementAndTelemetryRejectInvalidStatesPayloadsAndNonUtcTimestamps()
    {
        // Unassigned shelf cannot accept movements.
        var unassignedResp = await _client.PostAsJsonAsync("/api/v1/admin/shelves", new CreateShelfRequest("Unassigned"));
        Assert.Equal(HttpStatusCode.Created, unassignedResp.StatusCode);
        var unassigned = (await unassignedResp.Content.ReadFromJsonAsync<ShelfRegistrationResponse>())!;

        await using var unassignedHub = CreateHub();
        await unassignedHub.StartAsync();
        await unassignedHub.InvokeAsync<ShelfSummaryResponse>("JoinShelfGroup", unassigned.ShelfId, unassigned.HardwareToken);
        var noVariantErr = await Assert.ThrowsAsync<HubException>(() => unassignedHub.InvokeAsync<ShelfMovementResult>(
            "ReportShelfMovement", new ReportShelfMovementRequest(Guid.NewGuid(), 1, 1000, 0, true, UtcNow())));
        Assert.Contains("SHELF_VARIANT_NOT_ASSIGNED", noVariantErr.Message);

        // Disabled shelf rejects movements with SHELF_DISABLED.
        await _client.PatchAsJsonAsync($"/api/v1/admin/shelves/{_shelf.ShelfId}/status",
            new UpdateShelfStatusRequest(ShelfStatus.Disabled));
        await using var hub = CreateHub();
        await hub.StartAsync();
        await JoinAsync(hub);
        var disabledErr = await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync<ShelfMovementResult>(
            "ReportShelfMovement", new ReportShelfMovementRequest(Guid.NewGuid(), 1, 2000, 1000, true, UtcNow())));
        Assert.Contains("SHELF_DISABLED", disabledErr.Message);

        await _client.PatchAsJsonAsync($"/api/v1/admin/shelves/{_shelf.ShelfId}/status",
            new UpdateShelfStatusRequest(ShelfStatus.Active));

        // Invalid movement payloads fail validation before touching DB.
        var invalidMovements = new[]
        {
            new ReportShelfMovementRequest(Guid.NewGuid(), 1, 2000, 1000, false, UtcNow()),
            new ReportShelfMovementRequest(Guid.NewGuid(), 1, 2000, 2000, true, UtcNow()),
            new ReportShelfMovementRequest(Guid.NewGuid(), 1, -1, 1000, true, UtcNow()),
            new ReportShelfMovementRequest(Guid.NewGuid(), 0, 2000, 1000, true, UtcNow()),
            new ReportShelfMovementRequest(Guid.NewGuid(), 1, 2000, 1000, true, DateTime.SpecifyKind(UtcNow(), DateTimeKind.Unspecified)),
            new ReportShelfMovementRequest(Guid.NewGuid(), 1, 2000, 1000, true, DateTime.SpecifyKind(UtcNow(), DateTimeKind.Local)),
            new ReportShelfMovementRequest(Guid.NewGuid(), 1, 2000, 1000, true, UtcNow().AddMinutes(5))
        };
        foreach (var bad in invalidMovements)
        {
            var err = await Assert.ThrowsAsync<HubException>(() =>
                hub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement", bad));
            Assert.Contains("VALIDATION_FAILED", err.Message);
        }

        // Device telemetry cannot set Restocking via SignalR or HTTP.
        var hubRestockErr = await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync<ShelfTelemetryResponse>(
            "UpdateShelfTelemetry", new UpdateShelfTelemetryRequest(Status: ShelfStatus.Restocking, SwVersion: "  esp-v3  ")));
        Assert.Contains("VALIDATION_FAILED", hubRestockErr.Message);

        using var deviceHttp = _factory.CreateClient();
        deviceHttp.DefaultRequestHeaders.Add("X-Shelf-Token", _shelf.HardwareToken);
        var httpRestockResp = await deviceHttp.PatchAsJsonAsync($"/api/shelves/{_shelf.ShelfId}/telemetry",
            new UpdateShelfTelemetryRequest(Status: ShelfStatus.Restocking));
        Assert.Equal(HttpStatusCode.BadRequest, httpRestockResp.StatusCode);

        // Verify trimmed SwVersion is persisted cleanly.
        var trimResp = await hub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry",
            new UpdateShelfTelemetryRequest(SwVersion: "  esp-v3  "));
        Assert.NotNull(trimResp);
        await _factory.InDatabaseAsync(async db =>
        {
            var saved = await db.Shelves.SingleAsync(s => s.Id == _shelf.ShelfId);
            Assert.Equal("esp-v3", saved.SwVersion);
            Assert.Empty(await db.ShelfMovements.ToListAsync());
        });
    }

    [Fact]
    public async Task ProductToleranceOverrideAndHalfUnitCapAndZeroClampWorkCorrectly()
    {
        var heavyVariantId = Guid.NewGuid();
        var smallVariantId = Guid.NewGuid();
        await _factory.InDatabaseAsync(async db =>
        {
            var category = await db.Categories.FirstAsync();
            // 10kg product with admin override 0.2% -> ±20g instead of default 3% (±300g).
            var heavyProduct = new Product
            {
                Id = Guid.NewGuid(), CategoryId = category.Id, NameAr = "رز 10 كيلو", NameEn = "Rice 10kg",
                WeightTolerancePercent = 0.2m
            };
            // 10g product with large 60% override -> capped at (10 - 1) / 2 = 4g so k=1 never overlaps k=2.
            var smallProduct = new Product
            {
                Id = Guid.NewGuid(), CategoryId = category.Id, NameAr = "كيس صغير", NameEn = "Small Pack",
                WeightTolerancePercent = 60m
            };
            db.Products.AddRange(heavyProduct, smallProduct);
            db.ProductVariants.AddRange(
                new ProductVariant { Id = heavyVariantId, ProductId = heavyProduct.Id, Barcode = "6220000010000", WeightG = 10_000, PriceMinor = 30000 },
                new ProductVariant { Id = smallVariantId, ProductId = smallProduct.Id, Barcode = "6220000000010", WeightG = 10, PriceMinor = 500 });
            await db.SaveChangesAsync();
        });

        // 1. Verify Admin product override 0.2% on 10kg shelf (±20g).
        var heavyResp = await _client.PostAsJsonAsync("/api/v1/admin/shelves", new CreateShelfRequest("Heavy-Rice", heavyVariantId, 1));
        Assert.Equal(HttpStatusCode.Created, heavyResp.StatusCode);
        var heavyShelf = (await heavyResp.Content.ReadFromJsonAsync<ShelfRegistrationResponse>())!;

        await using var heavyHub = CreateHub();
        await heavyHub.StartAsync();
        await heavyHub.InvokeAsync<ShelfSummaryResponse>("JoinShelfGroup", heavyShelf.ShelfId, heavyShelf.HardwareToken);
        await heavyHub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry", new UpdateShelfTelemetryRequest(CurrentWeightG: 20_000));

        // -10050g (50g off) would pass default 3% (300g) but fails 0.2% (20g) -> Anomaly.
        var heavyAnomaly = await heavyHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 1, 20_000, 9_950, true, UtcNow()));
        Assert.Equal("Anomaly", heavyAnomaly.Movement.MovementType);
        Assert.Equal("WEIGHT_MISMATCH", heavyAnomaly.Movement.ReasonCode);

        // -10015g (15g off) passes 0.2% (20g) -> Pickup.
        var heavyPickup = await heavyHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 2, 20_000, 9_985, true, UtcNow()));
        Assert.Equal("Pickup", heavyPickup.Movement.MovementType);
        Assert.Equal(-1, heavyPickup.Movement.EstimatedQuantityDelta);
        Assert.Equal(1, heavyPickup.Shelf.EstimatedQuantity);

        // 2. Verify safety cap (4g) on 10g product and zero clamp.
        var smallResp = await _client.PostAsJsonAsync("/api/v1/admin/shelves", new CreateShelfRequest("Small-Items", smallVariantId, 1));
        Assert.Equal(HttpStatusCode.Created, smallResp.StatusCode);
        var smallShelf = (await smallResp.Content.ReadFromJsonAsync<ShelfRegistrationResponse>())!;

        await using var smallHub = CreateHub();
        await smallHub.StartAsync();
        await smallHub.InvokeAsync<ShelfSummaryResponse>("JoinShelfGroup", smallShelf.ShelfId, smallShelf.HardwareToken);
        await smallHub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry", new UpdateShelfTelemetryRequest(CurrentWeightG: 10));

        // -15g (5g off) exceeds 4g half-unit cap -> Anomaly.
        var tooFar = await smallHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 1, 20, 5, true, UtcNow()));
        Assert.Equal("Anomaly", tooFar.Movement.MovementType);

        // -14g (4g off) fits within 4g cap -> Pickup (k=1), qty clamps cleanly at 0.
        var accepted = await smallHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 2, 14, 0, true, UtcNow()));
        Assert.Equal("Pickup", accepted.Movement.MovementType);
        Assert.Equal(0, accepted.Shelf.EstimatedQuantity);

        var clampZero = await smallHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 3, 20, 0, true, UtcNow()));
        Assert.Equal("Pickup", clampZero.Movement.MovementType);
        Assert.Equal(-2, clampZero.Movement.EstimatedQuantityDelta);
        Assert.Equal(0, clampZero.Shelf.EstimatedQuantity);
    }

    [Fact]
    public async Task ConcurrentDuplicateMovementEventIdReturnsConsistentSingleRow()
    {
        await using var hub = CreateHub();
        await hub.StartAsync();
        await JoinAsync(hub);

        await hub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry",
            new UpdateShelfTelemetryRequest(CurrentWeightG: 3000));

        // Simulate a winning concurrent save with the same EventId right before SaveChanges commits.
        _factory.SimulateShelfMovementRace = true;
        var request = new ReportShelfMovementRequest(Guid.NewGuid(), 1, 3000, 2000, true, UtcNow());
        var result = await hub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement", request);

        Assert.Equal(request.EventId, result.EventId);
        Assert.Equal(2, result.NextSequence);
        await _factory.InDatabaseAsync(async db =>
        {
            var saved = Assert.Single(await db.ShelfMovements.ToListAsync());
            Assert.Equal(saved.Id, result.Movement.Id);
        });
    }

    [Fact]
    public async Task TelemetryDoesNotExitStaffRestockingMode()
    {
        var restockResp = await _client.PatchAsJsonAsync($"/api/v1/admin/shelves/{_shelf.ShelfId}/status",
            new UpdateShelfStatusRequest(ShelfStatus.Restocking));
        Assert.Equal(HttpStatusCode.OK, restockResp.StatusCode);

        await using var hub = CreateHub();
        await hub.StartAsync();
        await JoinAsync(hub);

        var telemetry = await hub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry",
            new UpdateShelfTelemetryRequest(BatteryPct: 82, Status: ShelfStatus.Active));
        Assert.Equal("restocking", telemetry.Status);
        Assert.Equal((short)82, telemetry.BatteryPct);

        await _factory.InDatabaseAsync(async db =>
        {
            var saved = await db.Shelves.SingleAsync(s => s.Id == _shelf.ShelfId);
            Assert.Equal(ShelfStatus.Restocking, saved.Status);
            Assert.Equal((short)82, saved.BatteryPct);
        });
    }

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    private Task<ShelfSummaryResponse> JoinAsync(HubConnection hub) =>
        hub.InvokeAsync<ShelfSummaryResponse>("JoinShelfGroup", _shelf.ShelfId, _shelf.HardwareToken);

    private HubConnection CreateHub(string? role = null) => new HubConnectionBuilder()
        .WithUrl("http://localhost/hubs/shelf", options =>
        {
            options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
            options.Transports = HttpTransportType.LongPolling;
            if (role is not null) options.AccessTokenProvider = () => Task.FromResult<string?>(_factory.CreateToken(role));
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
}
