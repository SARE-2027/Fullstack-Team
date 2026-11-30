using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using SARE.Application.Common.Security;
using SARE.Application.DTOs.Shelves;
using SARE.Domain.Cart;
using SARE.Domain.Catalog;
using SARE.Domain.Enums;

namespace SARE.Api.Tests;

public sealed class ShelfRegistrationAndDashboardTests : IAsyncLifetime
{
    private const string Route = "/api/v1/admin/shelves";
    private readonly MutableTimeProvider _time = new(new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero));
    private readonly CatalogApiFactory _factory;
    private HttpClient _client = null!;
    private Guid _variantId;

    public ShelfRegistrationAndDashboardTests()
    {
        _factory = new CatalogApiFactory { TimeProviderOverride = _time };
    }

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken());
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
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("Customer", HttpStatusCode.Forbidden)]
    [InlineData("Staff", HttpStatusCode.Forbidden)]
    [InlineData("Admin", HttpStatusCode.Created)]
    public async Task OnlyAdminsCanCreateShelves(string? role, HttpStatusCode expected)
    {
        SetRole(role);
        var response = await _client.PostAsJsonAsync(Route, new CreateShelfRequest("Aisle-1", _variantId, 2, "esp-v1"));
        Assert.Equal(expected, response.StatusCode);
        await _factory.InDatabaseAsync(async db =>
            Assert.Equal(expected == HttpStatusCode.Created ? 1 : 0, await db.Shelves.CountAsync()));
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("Customer", HttpStatusCode.Forbidden)]
    [InlineData("Staff", HttpStatusCode.Forbidden)]
    [InlineData("Admin", HttpStatusCode.OK)]
    public async Task OnlyAdminsCanAssignShelfVariant(string? role, HttpStatusCode expected)
    {
        var created = await CreateShelfAsync();
        SetRole(role);
        var response = await _client.PutAsJsonAsync($"{Route}/{created.ShelfId}/variant",
            new AssignShelfVariantRequest(_variantId, 3, "Aisle-2"));
        Assert.Equal(expected, response.StatusCode);
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("Customer", HttpStatusCode.Forbidden)]
    [InlineData("Staff", HttpStatusCode.OK)]
    [InlineData("Admin", HttpStatusCode.OK)]
    public async Task AdminAndStaffCanReadManageStatusReconcileAndViewDashboard(string? role, HttpStatusCode expected)
    {
        var created = await CreateShelfAsync(_variantId);
        SetRole(role);

        Assert.Equal(expected, (await _client.GetAsync(Route)).StatusCode);
        Assert.Equal(expected, (await _client.GetAsync($"{Route}/{created.ShelfId}")).StatusCode);
        Assert.Equal(expected, (await _client.GetAsync($"{Route}/{created.ShelfId}/movements")).StatusCode);
        Assert.Equal(expected, (await _client.PatchAsJsonAsync($"{Route}/{created.ShelfId}/status",
            new UpdateShelfStatusRequest(ShelfStatus.Restocking))).StatusCode);
        Assert.Equal(expected, (await _client.PostAsync($"{Route}/{created.ShelfId}/reconcile", null)).StatusCode);
        Assert.Equal(expected, (await _client.GetAsync("/api/v1/dashboard/shelves/summary")).StatusCode);
    }

    [Fact]
    public async Task RegistrationReturnsTokenOnceWithNoStoreAndStoresOnlySha256Hash()
    {
        var response = await _client.PostAsJsonAsync(Route, new CreateShelfRequest("  Top-Shelf  ", _variantId, 3, "  esp-v2  "));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(json.TryGetProperty("tokenHash", out _));
        var created = json.Deserialize<ShelfRegistrationResponse>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(32, created.ShelfId.Length);
        Assert.Equal(32, Convert.FromHexString(created.HardwareToken).Length);
        Assert.Equal("active", created.Status);
        Assert.Equal("Top-Shelf", created.Label);
        Assert.Equal(_variantId, created.VariantId);
        Assert.Equal(3, created.LowStockThreshold);
        Assert.Equal("esp-v2", created.SwVersion);

        await _factory.InDatabaseAsync(async db =>
        {
            var shelf = await db.Shelves.SingleAsync();
            Assert.Equal(TokenHasher.HashToken(created.HardwareToken), shelf.TokenHash);
            Assert.NotEqual(created.HardwareToken, shelf.TokenHash);
            Assert.Null(shelf.LastSeenAt);
            Assert.Equal(0, shelf.LastMovementSequence);
        });
    }

    [Fact]
    public async Task HubRegistrationGateIsClosedByDefaultAndControlledOnlyByAdmin()
    {
        await using var device = CreateHub();
        await using var staff = CreateHub("Staff");
        await using var admin = CreateHub("Admin");
        await device.StartAsync();
        await staff.StartAsync();
        await admin.StartAsync();

        await Assert.ThrowsAsync<HubException>(() => staff.InvokeAsync<bool>("SetShelfRegistrationOpen", true));
        await Assert.ThrowsAsync<HubException>(() => staff.InvokeAsync<bool>("GetShelfRegistrationOpen"));
        Assert.False(await admin.InvokeAsync<bool>("GetShelfRegistrationOpen"));

        var closed = await Assert.ThrowsAsync<HubException>(() =>
            device.InvokeAsync<ShelfRegistrationResponse>("RegisterShelf", new CreateShelfRequest("S1")));
        Assert.Contains("REGISTRATION_CLOSED", closed.Message);

        Assert.True(await admin.InvokeAsync<bool>("SetShelfRegistrationOpen", true));
        var registered = await device.InvokeAsync<ShelfRegistrationResponse>("RegisterShelf", new CreateShelfRequest("S1", _variantId));
        var joined = await device.InvokeAsync<ShelfSummaryResponse>("JoinShelfGroup", registered.ShelfId, registered.HardwareToken);
        Assert.Equal(registered.ShelfId, joined.ShelfId);
        Assert.Equal(0, joined.LastMovementSequence);
        Assert.Equal(1, joined.NextSequence);

        var duplicate = await Assert.ThrowsAsync<HubException>(() =>
            device.InvokeAsync<ShelfRegistrationResponse>("RegisterShelf", new CreateShelfRequest("S2")));
        Assert.Contains("SHELF_ALREADY_JOINED", duplicate.Message);

        Assert.False(await admin.InvokeAsync<bool>("SetShelfRegistrationOpen", false));
    }

    [Fact]
    public async Task DashboardSummaryAccuratelyCountsStatusesTelemetryStockAndMovements()
    {
        var s1 = await CreateShelfAsync(_variantId); // active, online, low battery, low stock, 1 overdue + 1 pending
        var s2 = await CreateShelfAsync(_variantId); // restocking, offline, 1 attention
        var s3 = await CreateShelfAsync(_variantId); // disabled, online

        await _factory.InDatabaseAsync(async db =>
        {
            var now = _time.GetUtcNow().UtcDateTime;
            var shelf1 = await db.Shelves.SingleAsync(s => s.Id == s1.ShelfId);
            shelf1.LastSeenAt = now.AddSeconds(-30);
            shelf1.BatteryPct = 8;
            shelf1.EstimatedQuantity = 1;
            shelf1.CurrentWeightG = 1000;

            var shelf2 = await db.Shelves.SingleAsync(s => s.Id == s2.ShelfId);
            shelf2.Status = ShelfStatus.Restocking;
            shelf2.LastSeenAt = now.AddSeconds(-500);
            shelf2.BatteryPct = 90;
            shelf2.EstimatedQuantity = 5;
            shelf2.CurrentWeightG = 5000;

            var shelf3 = await db.Shelves.SingleAsync(s => s.Id == s3.ShelfId);
            shelf3.Status = ShelfStatus.Disabled;
            shelf3.LastSeenAt = now.AddSeconds(-10);
            shelf3.BatteryPct = 80;
            shelf3.EstimatedQuantity = 0;

            db.ShelfMovements.AddRange(
                new ShelfMovement
                {
                    Id = Guid.NewGuid(), EventId = Guid.NewGuid(), Sequence = 1, ShelfId = s1.ShelfId,
                    VariantId = _variantId, WeightBeforeG = 3000, WeightAfterG = 2000, WeightDeltaG = -1000,
                    EstimatedQuantityDelta = -1, RemainingQuantity = 1, MovementType = ShelfMovementType.Pickup,
                    ResolutionStatus = ShelfMovementStatus.Pending, PayloadHash = "h1",
                    OccurredAtUtc = now.AddSeconds(-240), CreatedAt = now.AddSeconds(-240)
                },
                new ShelfMovement
                {
                    Id = Guid.NewGuid(), EventId = Guid.NewGuid(), Sequence = 2, ShelfId = s1.ShelfId,
                    VariantId = _variantId, WeightBeforeG = 2000, WeightAfterG = 1000, WeightDeltaG = -1000,
                    EstimatedQuantityDelta = -1, RemainingQuantity = 1, MovementType = ShelfMovementType.Pickup,
                    ResolutionStatus = ShelfMovementStatus.Pending, PayloadHash = "h2",
                    OccurredAtUtc = now.AddSeconds(-30), CreatedAt = now.AddSeconds(-30)
                },
                new ShelfMovement
                {
                    Id = Guid.NewGuid(), EventId = Guid.NewGuid(), Sequence = 1, ShelfId = s2.ShelfId,
                    VariantId = _variantId, WeightBeforeG = 5000, WeightAfterG = 5500, WeightDeltaG = 500,
                    EstimatedQuantityDelta = 0, RemainingQuantity = 0, MovementType = ShelfMovementType.ForeignObject,
                    ResolutionStatus = ShelfMovementStatus.RequiresAttention, ReasonCode = "FOREIGN_OBJECT",
                    PayloadHash = "h3", OccurredAtUtc = now.AddSeconds(-10), CreatedAt = now.AddSeconds(-10)
                });
            await db.SaveChangesAsync();
        });

        SetRole("Staff");
        var summary = (await _client.GetFromJsonAsync<ShelfDashboardSummaryResponse>("/api/v1/dashboard/shelves/summary"))!;
        Assert.Equal(3, summary.TotalShelves);
        Assert.Equal(1, summary.ActiveShelves);
        Assert.Equal(1, summary.DisabledShelves);
        Assert.Equal(1, summary.RestockingShelves);
        Assert.Equal(2, summary.OnlineShelves);
        Assert.Equal(1, summary.OfflineShelves);
        Assert.Equal(1, summary.LowStockShelves);
        Assert.Equal(1, summary.LowBatteryShelves);
        Assert.Equal(2, summary.PendingPickupUnits);
        Assert.Equal(1, summary.OverduePickupUnits);
        Assert.Equal(1, summary.OpenAttentionMovements);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("Customer", false)]
    [InlineData("Staff", true)]
    [InlineData("Admin", true)]
    public async Task OnlyAdminAndStaffCanJoinShelvesDashboardGroup(string? role, bool allowed)
    {
        await using var hub = CreateHub(role);
        await hub.StartAsync();

        if (allowed)
        {
            await hub.InvokeAsync("JoinShelvesGroup");
            await hub.InvokeAsync("LeaveShelvesGroup");
        }
        else
        {
            await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("JoinShelvesGroup"));
        }
    }

    [Fact]
    public async Task NotFoundAndVariantAssignmentRecalculatesOrResetsStock()
    {
        SetRole("Admin");
        var missingShelf = "missing-shelf-id";
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"{Route}/{missingShelf}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PutAsJsonAsync($"{Route}/{missingShelf}/variant",
            new AssignShelfVariantRequest(_variantId))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PatchAsJsonAsync($"{Route}/{missingShelf}/status",
            new UpdateShelfStatusRequest(ShelfStatus.Disabled))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync($"{Route}/{missingShelf}/reconcile", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"{Route}/{missingShelf}/movements")).StatusCode);

        var unknownVariant = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsJsonAsync(Route,
            new CreateShelfRequest("S-BAD", unknownVariant))).StatusCode);

        var shelf = await CreateShelfAsync(variantId: null);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PutAsJsonAsync($"{Route}/{shelf.ShelfId}/variant",
            new AssignShelfVariantRequest(unknownVariant))).StatusCode);

        // Seed weight before assigning variant, then assign and unassign.
        using var deviceHttp = _factory.CreateClient();
        deviceHttp.DefaultRequestHeaders.Add("X-Shelf-Token", shelf.HardwareToken);
        var telemetry = await deviceHttp.PatchAsJsonAsync($"/api/shelves/{shelf.ShelfId}/telemetry",
            new UpdateShelfTelemetryRequest(CurrentWeightG: 3000));
        Assert.Equal(HttpStatusCode.OK, telemetry.StatusCode);

        var assignedResp = await _client.PutAsJsonAsync($"{Route}/{shelf.ShelfId}/variant",
            new AssignShelfVariantRequest(_variantId, 4, "Dairy-Reassigned"));
        Assert.Equal(HttpStatusCode.OK, assignedResp.StatusCode);
        var assigned = (await assignedResp.Content.ReadFromJsonAsync<ShelfSummaryResponse>())!;
        Assert.Equal(3, assigned.EstimatedQuantity);
        Assert.Equal("Dairy-Reassigned", assigned.Label);
        Assert.Equal(4, assigned.LowStockThreshold);
        Assert.True(assigned.IsLowStock);

        var unassignedResp = await _client.PutAsJsonAsync($"{Route}/{shelf.ShelfId}/variant",
            new AssignShelfVariantRequest(null));
        Assert.Equal(HttpStatusCode.OK, unassignedResp.StatusCode);
        var unassigned = (await unassignedResp.Content.ReadFromJsonAsync<ShelfSummaryResponse>())!;
        Assert.Null(unassigned.VariantId);
        Assert.Equal(0, unassigned.EstimatedQuantity);
        Assert.False(unassigned.IsLowStock);
    }

    private async Task<ShelfRegistrationResponse> CreateShelfAsync(Guid? variantId = null)
    {
        SetRole("Admin");
        var response = await _client.PostAsJsonAsync(Route, new CreateShelfRequest("Shelf-A", variantId));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ShelfRegistrationResponse>())!;
    }

    private void SetRole(string? role) => _client.DefaultRequestHeaders.Authorization =
        role is null ? null : new AuthenticationHeaderValue("Bearer", _factory.CreateToken(role));

    private HubConnection CreateHub(string? role = null) => new HubConnectionBuilder()
        .WithUrl("http://localhost/hubs/shelf", options =>
        {
            options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
            options.Transports = HttpTransportType.LongPolling;
            if (role is not null) options.AccessTokenProvider = () => Task.FromResult<string?>(_factory.CreateToken(role));
        }).Build();

    private sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => initial;
    }
}
