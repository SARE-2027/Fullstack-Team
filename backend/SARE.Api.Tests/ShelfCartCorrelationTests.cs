using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using SARE.Application.DTOs.Cart;
using SARE.Application.DTOs.Shelves;
using SARE.Domain.Catalog;
using SARE.Domain.Enums;

namespace SARE.Api.Tests;

public sealed class ShelfCartCorrelationTests : IAsyncLifetime
{
    private const string MilkBarcode = "6220000002000";
    private readonly MutableTimeProvider _time = new(new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero));
    private readonly CatalogApiFactory _factory;
    private HttpClient _client = null!;
    private Guid _variantId;
    private CartRegistrationResponse _cart = null!;
    private ShelfRegistrationResponse _shelf = null!;

    public ShelfCartCorrelationTests()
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
            var category = new Category { Id = Guid.NewGuid(), NameAr = "مشروبات", NameEn = "Beverages" };
            var product = new Product { Id = Guid.NewGuid(), CategoryId = category.Id, NameAr = "عصير", NameEn = "Juice" };
            _variantId = Guid.NewGuid();
            db.Categories.Add(category);
            db.Products.Add(product);
            db.ProductVariants.Add(new ProductVariant
            {
                Id = _variantId, ProductId = product.Id, Barcode = MilkBarcode, WeightG = 500, PriceMinor = 2500
            });
            await db.SaveChangesAsync();
        });

        var cartResp = await _client.PostAsJsonAsync("/api/v1/admin/carts", new CreateCartRequest("pi-v1"));
        Assert.Equal(HttpStatusCode.Created, cartResp.StatusCode);
        _cart = (await cartResp.Content.ReadFromJsonAsync<CartRegistrationResponse>())!;

        var shelfResp = await _client.PostAsJsonAsync("/api/v1/admin/shelves", new CreateShelfRequest("Juice-Shelf", _variantId));
        Assert.Equal(HttpStatusCode.Created, shelfResp.StatusCode);
        _shelf = (await shelfResp.Content.ReadFromJsonAsync<ShelfRegistrationResponse>())!;
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task CartEnterMatchesPendingShelfPickupFifoAndPublishesDashboardUpdate()
    {
        await using var shelfHub = CreateHub("/hubs/shelf");
        await using var cartHub = CreateHub("/hubs/cart");
        await using var adminShelfHub = CreateHub("/hubs/shelf", "Admin");
        var shelfUpdates = Listen<ShelfSummaryResponse>(adminShelfHub, "ShelfUpdated");
        var movementUpdates = Listen<ShelfMovementResponse>(adminShelfHub, "ShelfMovementUpdated");

        await shelfHub.StartAsync();
        await cartHub.StartAsync();
        await adminShelfHub.StartAsync();
        await adminShelfHub.InvokeAsync("JoinShelvesGroup");

        await shelfHub.InvokeAsync<ShelfSummaryResponse>("JoinShelfGroup", _shelf.ShelfId, _shelf.HardwareToken);
        await cartHub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", _cart.CartId, _cart.HardwareToken);

        await shelfHub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry",
            new UpdateShelfTelemetryRequest(CurrentWeightG: 5000));
        await ReadAsync(shelfUpdates);

        // Pick 2 units in one shelf movement (RemainingQuantity = 2, Pending).
        var pickup = await shelfHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 1, 5000, 4000, true, UtcNow()));
        await ReadAsync(shelfUpdates);
        await ReadAsync(movementUpdates);
        Assert.Equal(2, pickup.Shelf.PendingPickupCount);

        var session = await cartHub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());
        var bootId = Guid.NewGuid();

        // Scan alone must NOT match a shelf pickup until physical Enter places it into the basket.
        var scan = await cartHub.InvokeAsync<CartMovementResult>("ReportCartMovement", session.SessionId,
            new CartMovementRequest(Guid.NewGuid(), Guid.NewGuid(), 1, bootId, UtcNow(), UtcNow(),
                [new(CartItemAction.Scan, MilkBarcode, CartItemSource.Scanner)]));
        Assert.Equal("Accepted", scan.Movement.Status);
        Assert.False(movementUpdates.Reader.TryRead(out _));

        // First Enter places the scanned unit (PlacementConfirmed) -> RemainingQuantity goes 2 -> 1.
        var enter1 = await cartHub.InvokeAsync<CartMovementResult>("ReportCartMovement", session.SessionId,
            new CartMovementRequest(Guid.NewGuid(), Guid.NewGuid(), 2, bootId, UtcNow(), UtcNow(),
                [new(CartItemAction.Enter, MilkBarcode, CartItemSource.Vision, 0.96f)],
                new BasketWeightDto(0, 500, true)));
        Assert.Equal("Accepted", enter1.Movement.Status);

        var partialSummary = await ReadAsync(shelfUpdates);
        var partialMove = await ReadAsync(movementUpdates);
        Assert.Equal(1, partialSummary.PendingPickupCount);
        Assert.Equal(1, partialMove.RemainingQuantity);
        Assert.Equal("Pending", partialMove.ResolutionStatus);
        Assert.True(partialMove.IsMatched);
        Assert.Equal(session.SessionId, partialMove.MatchedSessionId);

        // Second Enter -> RemainingQuantity reaches 0 and ResolutionStatus becomes MatchedToCart.
        var enter2 = await cartHub.InvokeAsync<CartMovementResult>("ReportCartMovement", session.SessionId,
            new CartMovementRequest(Guid.NewGuid(), Guid.NewGuid(), 3, bootId, UtcNow(), UtcNow(),
                [new(CartItemAction.Enter, MilkBarcode, CartItemSource.Vision, 0.98f)],
                new BasketWeightDto(500, 1000, true)));
        Assert.Equal("Accepted", enter2.Movement.Status);

        var finalSummary = await ReadAsync(shelfUpdates);
        var finalMove = await ReadAsync(movementUpdates);
        Assert.Equal(0, finalSummary.PendingPickupCount);
        Assert.Equal(0, finalMove.RemainingQuantity);
        Assert.Equal("MatchedToCart", finalMove.ResolutionStatus);
        Assert.Equal(enter2.Movement.MovementId, finalMove.MatchedCartMovementId);
    }

    [Fact]
    public async Task ExpiredPickupsAndAnomaliesAreNeverMatchedToCartMovements()
    {
        await using var shelfHub = CreateHub("/hubs/shelf");
        await using var cartHub = CreateHub("/hubs/cart");
        await shelfHub.StartAsync();
        await cartHub.StartAsync();

        await shelfHub.InvokeAsync<ShelfSummaryResponse>("JoinShelfGroup", _shelf.ShelfId, _shelf.HardwareToken);
        await cartHub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", _cart.CartId, _cart.HardwareToken);
        await shelfHub.InvokeAsync<ShelfTelemetryResponse>("UpdateShelfTelemetry",
            new UpdateShelfTelemetryRequest(CurrentWeightG: 3000));

        // 1. Valid pickup that expires after 181s.
        var expiredPickup = await shelfHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 1, 3000, 2500, true, UtcNow()));
        // 2. Anomaly movement on shelf.
        var anomaly = await shelfHub.InvokeAsync<ShelfMovementResult>("ReportShelfMovement",
            new ReportShelfMovementRequest(Guid.NewGuid(), 2, 2500, 2300, true, UtcNow()));
        Assert.Equal("RequiresAttention", anomaly.Movement.ResolutionStatus);

        _time.Advance(TimeSpan.FromSeconds(181));
        var session = await cartHub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());
        var enter = await cartHub.InvokeAsync<CartMovementResult>("ReportCartMovement", session.SessionId,
            new CartMovementRequest(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), UtcNow(), UtcNow(),
                [new(CartItemAction.Enter, MilkBarcode, CartItemSource.Vision, 0.95f)],
                new BasketWeightDto(0, 500, true)));
        Assert.Equal("Accepted", enter.Movement.Status);

        var movements = await _client.GetFromJsonAsync<List<ShelfMovementResponse>>(
            $"/api/v1/admin/shelves/{_shelf.ShelfId}/movements");
        var expired = movements!.Single(m => m.Id == expiredPickup.Movement.Id);
        var anom = movements!.Single(m => m.Id == anomaly.Movement.Id);
        Assert.False(expired.IsMatched);
        Assert.True(expired.IsOverdue);
        Assert.Equal("Pending", expired.ResolutionStatus);
        Assert.False(anom.IsMatched);
        Assert.Equal("RequiresAttention", anom.ResolutionStatus);
    }

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    private HubConnection CreateHub(string path, string? role = null) => new HubConnectionBuilder()
        .WithUrl($"http://localhost{path}", options =>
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
