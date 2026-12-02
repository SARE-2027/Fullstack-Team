using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SARE.Api.Services;
using SARE.Application.Common.DTOs;
using SARE.Application.Common.Interfaces;
using SARE.Application.Common.Security;
using SARE.Application.DTOs.Cart;
using SARE.Domain.Cart;
using SARE.Domain.Catalog;
using SARE.Domain.Enums;
using SARE.Domain.Users;

namespace SARE.Api.Tests;

public sealed class SessionCartIntegrationTests : IAsyncLifetime
{
    private readonly CatalogApiFactory _factory = new();
    private HttpClient _client = null!;
    private const string CartId = "C-TEST";
    private const string CartToken = "test-device-secret";
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _adminId = Guid.NewGuid();
    private readonly Guid _variantId = Guid.NewGuid();
    private readonly Guid _productId = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient();
        _client.DefaultRequestHeaders.Add("X-Cart-Token", CartToken);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken(UserRoles.Admin, subject: _adminId.ToString()));
        await _factory.InDatabaseAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            db.Carts.Add(new SARE.Domain.Cart.Cart { Id = CartId, TokenHash = TokenHasher.HashToken(CartToken), BatteryPct = 90 });
            db.Users.AddRange(
                new User { Id = _userId, Name = "Customer", UserName = "customer", NfcUid = "NFC-TEST" },
                new User { Id = _adminId, Name = "Admin", UserName = "admin" });
            var category = new Category { Id = Guid.NewGuid(), NameAr = "تصنيف", NameEn = "Category" };
            var product = new Product
            {
                Id = _productId, CategoryId = category.Id, NameAr = "منتج", NameEn = "Product",
                ImageUrl = "/images/session-product.jpg"
            };
            db.Categories.Add(category); db.Products.Add(product);
            db.ProductVariants.Add(new ProductVariant { Id = _variantId, ProductId = product.Id, Barcode = "ITEM-1", PriceMinor = 100, WeightG = 50 });
            await db.SaveChangesAsync();
        });
    }
    public async Task DisposeAsync() { _client.Dispose(); await _factory.DisposeAsync(); }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("Customer", HttpStatusCode.Forbidden)]
    [InlineData("Staff", HttpStatusCode.OK)]
    [InlineData("Admin", HttpStatusCode.OK)]
    public async Task StaffAndAdminsCanLoadAllSessions(string? role, HttpStatusCode expected)
    {
        _client.DefaultRequestHeaders.Authorization = role is not null
            ? new AuthenticationHeaderValue("Bearer", _factory.CreateToken(role))
            : null;
        var response = await _client.GetAsync("/api/v1/sessions");
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK)
        {
            var page = (await response.Content.ReadFromJsonAsync<PagedResponse<CartSummaryResponse>>())!;
            Assert.Empty(page.Items);
            Assert.Equal(0, page.TotalCount);
            Assert.Equal(1, page.Page);
            Assert.Equal(20, page.PageSize);
        }
    }

    [Fact]
    public async Task SessionRoutesAndMovementAcknowledgementsUseTheSameFullContract()
    {
        await using var hub = CreateHub();
        var updates = ListenForSessionUpdates(hub);
        await hub.StartAsync();
        await hub.InvokeAsync("JoinCartGroup", CartId, CartToken);

        var startResponse = await _client.PostAsJsonAsync("/api/v1/sessions",
            new StartSessionRequest(CartId, UserId: _userId));
        Assert.Equal(HttpStatusCode.Created, startResponse.StatusCode);
        var started = (await startResponse.Content.ReadFromJsonAsync<CartSummaryResponse>())!;
        Assert.Equal(_userId, started.UserId);
        Assert.Equal("Customer", started.UserName);
        Assert.Equal(JsonSerializer.Serialize(started), JsonSerializer.Serialize(await ReadUpdateAsync(updates)));

        var request = CreateScanRequest(started.SessionId);
        var addResponse = await _client.PostAsJsonAsync($"/api/v1/sessions/{started.SessionId}/movements", request);
        Assert.Equal(HttpStatusCode.OK, addResponse.StatusCode);
        var result = (await addResponse.Content.ReadFromJsonAsync<CartMovementResult>())!;
        var summary = result.Session;
        Assert.Equal("Accepted", result.Movement.Status);
        Assert.NotNull(summary);
        var item = Assert.Single(summary.Items);
        Assert.Equal(_productId, item.ProductId);
        Assert.Equal(_variantId, item.VariantId);
        Assert.Equal("/images/session-product.jpg", item.ImageUrl);
        Assert.Equal(50, item.ExpectedWeightG);
        Assert.Equal(CartItemSource.Scanner, item.Source);
        Assert.Equal(100, item.UnitPriceMinor);
        var expected = JsonSerializer.Serialize(summary);
        Assert.Equal(expected, JsonSerializer.Serialize(await ReadUpdateAsync(updates)));

        foreach (var route in new[]
        {
            $"/api/v1/sessions/{started.SessionId}",
            $"/api/v1/carts/{CartId}/session"
        })
        {
            Assert.Equal(expected, JsonSerializer.Serialize(await _client.GetFromJsonAsync<CartSummaryResponse>(route)));
        }
        var joined = await hub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", CartId, CartToken);
        Assert.Equal(expected, JsonSerializer.Serialize(joined));
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken("Admin", subject: _adminId.ToString()));
        var all = (await _client.GetFromJsonAsync<PagedResponse<CartSummaryResponse>>("/api/v1/sessions"))!;
        Assert.Equal(1, all.TotalCount);
        Assert.Equal(expected, JsonSerializer.Serialize(Assert.Single(all.Items)));

        var retry = await _client.PostAsJsonAsync($"/api/v1/sessions/{started.SessionId}/movements", request);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(expected, JsonSerializer.Serialize((await retry.Content.ReadFromJsonAsync<CartMovementResult>())!.Session));

        // Even if the request body tries to pass another user's ClosedByUserId, the server binds it from JWT.
        var closeResponse = await _client.PostAsJsonAsync($"/api/v1/sessions/{started.SessionId}/close",
            new CloseSessionRequest(_userId, CloseReason.StaffClosed));
        Assert.Equal(HttpStatusCode.OK, closeResponse.StatusCode);
        var closed = (await closeResponse.Content.ReadFromJsonAsync<CartSummaryResponse>())!;
        Assert.Equal("closed", closed.Status);
        Assert.Equal(_adminId, closed.ClosedByUserId);
        Assert.Equal(JsonSerializer.Serialize(closed), JsonSerializer.Serialize(await ReadUpdateAsync(updates)));
        var closedRetry = await _client.PostAsJsonAsync($"/api/v1/sessions/{started.SessionId}/movements", request);
        Assert.Equal(HttpStatusCode.OK, closedRetry.StatusCode);
        Assert.Equal(JsonSerializer.Serialize(closed),
            JsonSerializer.Serialize((await closedRetry.Content.ReadFromJsonAsync<CartMovementResult>())!.Session));
        Assert.False(updates.Reader.TryRead(out _));
    }

    [Fact]
    public async Task CloseRecalculatesOnlyActiveItemsUsingStoredPrices()
    {
        var session = await StartAsync(new StartSessionRequest(CartId));
        for (var index = 0; index < 2; index++)
        {
            Assert.Equal(HttpStatusCode.OK,
                (await _client.PostAsJsonAsync($"/api/v1/sessions/{session.SessionId}/movements", CreateScanRequest(session.SessionId))).StatusCode);
        }
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.SessionItems.OrderBy(item => item.AddedAt).FirstAsync()).RemovedAt = DateTime.UtcNow;
            (await db.ProductVariants.SingleAsync()).PriceMinor = 999;
            await db.SaveChangesAsync();
        });
        var response = await _client.PostAsJsonAsync($"/api/v1/sessions/{session.SessionId}/close", new CloseSessionRequest());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var closed = (await response.Content.ReadFromJsonAsync<CartSummaryResponse>())!;
        Assert.Equal(100, closed.TotalMinor);
        Assert.Equal(1, closed.ItemsCount);
        Assert.Equal(100, Assert.Single(closed.Items).UnitPriceMinor);
    }

    [Fact]
    public async Task AllSessionsRequestIncludesEveryCartItsItemsAndClosureMetadata()
    {
        await AddOtherCartAsync();
        var first = await StartAsync(new StartSessionRequest(CartId, "NFC-TEST"));
        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsJsonAsync($"/api/v1/sessions/{first.SessionId}/movements", CreateScanRequest(first.SessionId))).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsJsonAsync($"/api/v1/sessions/{first.SessionId}/close",
                new CloseSessionRequest(_userId, CloseReason.Abandoned))).StatusCode);
        var second = await StartAsync(new StartSessionRequest("C-OTHER"));

        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken("Admin"));
        var page = (await _client.GetFromJsonAsync<PagedResponse<CartSummaryResponse>>("/api/v1/sessions"))!;
        var sessions = page.Items;
        Assert.Equal(2, page.TotalCount);
        Assert.Equal(2, sessions.Count);
        Assert.Equal(second.SessionId, sessions[0].SessionId);
        var closed = sessions.Single(session => session.SessionId == first.SessionId);
        Assert.Equal("abandoned", closed.Status);
        Assert.Equal("abandoned", closed.CloseReason);
        Assert.Equal(_adminId, closed.ClosedByUserId);
        Assert.NotNull(closed.ClosedAt);
        Assert.Equal("Customer", closed.UserName);
        Assert.Equal(100, closed.TotalMinor);
        Assert.Equal(1, closed.ItemsCount);
        Assert.Equal(_variantId, Assert.Single(closed.Items).VariantId);
        Assert.Equal(100, closed.Items[0].UnitPriceMinor);
        Assert.Equal("منتج", closed.Items[0].NameAr);
        Assert.True(closed.UpdatedAt >= closed.StartedAt);
        Assert.Empty(sessions[0].Items);
        var detail = await _client.GetFromJsonAsync<CartSummaryResponse>($"/api/v1/sessions/{first.SessionId}");
        Assert.Equal(JsonSerializer.Serialize(detail), JsonSerializer.Serialize(closed));
    }

    [Fact]
    public async Task SessionsPaginationOrdersOpenFirstAndSupportsStatusCartAndBasketStateFilters()
    {
        await AddOtherCartAsync();
        // Start an older open session on C-TEST first
        var olderOpen = await StartAsync(new StartSessionRequest(CartId));

        // Start a NEWER session on C-OTHER and close it so its StartedAt is strictly newer than olderOpen
        await Task.Delay(15);
        var newerClosed = await StartAsync(new StartSessionRequest("C-OTHER"));
        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsJsonAsync($"/api/v1/sessions/{newerClosed.SessionId}/close", new CloseSessionRequest())).StatusCode);

        // Start a second open session on C-OTHER (newest overall) and freeze it into NeedsStaff
        await Task.Delay(15);
        var newestOpenNeedsStaff = await StartAsync(new StartSessionRequest("C-OTHER"));
        var staffReq = await _client.PostAsJsonAsync(
            $"/api/v1/sessions/{newestOpenNeedsStaff.SessionId}/staff-request",
            new CartAuditCommand(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), newestOpenNeedsStaff.Version) { Reason = "Need help" });
        Assert.Equal(HttpStatusCode.OK, staffReq.StatusCode);

        // Unfiltered list: open sessions ALWAYS come before closed sessions, even when closed is newer than olderOpen
        var all = (await _client.GetFromJsonAsync<PagedResponse<CartSummaryResponse>>("/api/v1/sessions?page=1&pageSize=10"))!;
        Assert.Equal(3, all.TotalCount);
        Assert.Equal(
            [newestOpenNeedsStaff.SessionId, olderOpen.SessionId, newerClosed.SessionId],
            all.Items.Select(s => s.SessionId).ToArray());

        // Pagination slices cleanly across pages and beyond the last page
        var page1 = (await _client.GetFromJsonAsync<PagedResponse<CartSummaryResponse>>("/api/v1/sessions?page=1&pageSize=2"))!;
        Assert.Equal(3, page1.TotalCount);
        Assert.Equal([newestOpenNeedsStaff.SessionId, olderOpen.SessionId], page1.Items.Select(s => s.SessionId).ToArray());

        var page2 = (await _client.GetFromJsonAsync<PagedResponse<CartSummaryResponse>>("/api/v1/sessions?page=2&pageSize=2"))!;
        Assert.Equal(3, page2.TotalCount);
        Assert.Equal([newerClosed.SessionId], page2.Items.Select(s => s.SessionId).ToArray());

        var beyond = (await _client.GetFromJsonAsync<PagedResponse<CartSummaryResponse>>("/api/v1/sessions?page=5&pageSize=2"))!;
        Assert.Equal(3, beyond.TotalCount);
        Assert.Empty(beyond.Items);

        // Filter by status=open (live dashboard snapshot)
        var openOnly = (await _client.GetFromJsonAsync<PagedResponse<CartSummaryResponse>>("/api/v1/sessions?status=open"))!;
        Assert.Equal(2, openOnly.TotalCount);
        Assert.All(openOnly.Items, s => Assert.Equal("open", s.Status));

        // Filter by status=closed
        var closedOnly = (await _client.GetFromJsonAsync<PagedResponse<CartSummaryResponse>>("/api/v1/sessions?status=closed"))!;
        Assert.Equal(1, closedOnly.TotalCount);
        Assert.Equal(newerClosed.SessionId, Assert.Single(closedOnly.Items).SessionId);

        // Filter by cartId
        var cartFiltered = (await _client.GetFromJsonAsync<PagedResponse<CartSummaryResponse>>($"/api/v1/sessions?cartId={CartId}"))!;
        Assert.Equal(1, cartFiltered.TotalCount);
        Assert.Equal(olderOpen.SessionId, Assert.Single(cartFiltered.Items).SessionId);

        // Filter by basketState=NeedsStaff
        var needsStaff = (await _client.GetFromJsonAsync<PagedResponse<CartSummaryResponse>>("/api/v1/sessions?status=open&basketState=NeedsStaff"))!;
        Assert.Equal(1, needsStaff.TotalCount);
        Assert.Equal(newestOpenNeedsStaff.SessionId, Assert.Single(needsStaff.Items).SessionId);
    }

    [Theory]
    [InlineData("page=0")]
    [InlineData("pageSize=0")]
    [InlineData("pageSize=101")]
    [InlineData("page=2147483647&pageSize=100")]
    [InlineData("cartId=012345678901234567890123456789012")]
    public async Task SessionsPaginationRejectsInvalidQueries(string query)
    {
        var response = await _client.GetAsync($"/api/v1/sessions?{query}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task AdminReceivesEveryFullSessionAndEachCartReceivesOnlyItsOwnChanges()
    {
        await AddOtherCartAsync();
        await using var adminHub = CreateHub("Admin");
        await using var cartHub = CreateHub();
        await using var otherCartHub = CreateHub();
        var adminUpdates = ListenForSessionUpdates(adminHub);
        var cartUpdates = ListenForSessionUpdates(cartHub);
        var otherCartUpdates = ListenForSessionUpdates(otherCartHub);
        await adminHub.StartAsync();
        await cartHub.StartAsync();
        await otherCartHub.StartAsync();
        await adminHub.InvokeAsync("JoinSessionsGroup");
        // Membership of both groups must still produce only one SessionUpdated event.
        await adminHub.InvokeAsync("JoinCartGroup", CartId, CartToken);
        await cartHub.InvokeAsync("JoinCartGroup", CartId, CartToken);
        await otherCartHub.InvokeAsync("JoinCartGroup", "C-OTHER", CartToken);

        var first = await StartAsync(new StartSessionRequest(CartId));
        Assert.Equal(first.SessionId, (await ReadUpdateAsync(adminUpdates)).SessionId);
        Assert.Equal(first.SessionId, (await ReadUpdateAsync(cartUpdates)).SessionId);
        var secondResponse = await _client.PostAsJsonAsync("/api/v1/sessions", new StartSessionRequest("C-OTHER"));
        Assert.Equal(HttpStatusCode.Created, secondResponse.StatusCode);
        var second = (await secondResponse.Content.ReadFromJsonAsync<CartSummaryResponse>())!;
        Assert.Equal(second.SessionId, (await ReadUpdateAsync(adminUpdates)).SessionId);
        Assert.Equal(second.SessionId, (await ReadUpdateAsync(otherCartUpdates)).SessionId);

        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsJsonAsync($"/api/v1/sessions/{first.SessionId}/movements", CreateScanRequest(first.SessionId))).StatusCode);
        var added = await ReadUpdateAsync(adminUpdates);
        Assert.Equal(first.SessionId, added.SessionId);
        Assert.Equal(100, added.TotalMinor);
        Assert.Equal(1, added.ItemsCount);
        Assert.Equal(_variantId, Assert.Single(added.Items).VariantId);
        Assert.Equal(100, added.Items[0].UnitPriceMinor);
        Assert.Equal("منتج", added.Items[0].NameAr);
        Assert.True(added.UpdatedAt >= first.UpdatedAt);
        Assert.True(long.Parse(added.Version) > long.Parse(first.Version));
        Assert.Equal(JsonSerializer.Serialize(added), JsonSerializer.Serialize(await ReadUpdateAsync(cartUpdates)));
        var current = await _client.GetFromJsonAsync<CartSummaryResponse>($"/api/v1/sessions/{first.SessionId}");
        Assert.Equal(JsonSerializer.Serialize(current), JsonSerializer.Serialize(added));

        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsJsonAsync($"/api/v1/sessions/{first.SessionId}/close",
                new CloseSessionRequest(Reason: CloseReason.Abandoned))).StatusCode);
        var abandoned = await ReadUpdateAsync(adminUpdates);
        Assert.Equal("abandoned", abandoned.Status);
        Assert.Single(abandoned.Items);
        Assert.NotNull(abandoned.ClosedAt);
        Assert.Equal("abandoned", (await ReadUpdateAsync(cartUpdates)).Status);

        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsync($"/api/v1/sessions/{second.SessionId}/checkout", null)).StatusCode);
        var closed = await ReadUpdateAsync(adminUpdates);
        Assert.Equal(second.SessionId, closed.SessionId);
        Assert.Equal("closed", closed.Status);
        Assert.Equal(second.SessionId, (await ReadUpdateAsync(otherCartUpdates)).SessionId);
        Assert.False(adminUpdates.Reader.TryRead(out _));
        Assert.False(cartUpdates.Reader.TryRead(out _));
        Assert.False(otherCartUpdates.Reader.TryRead(out _));
    }

    [Fact]
    public async Task FailedSessionWritesDoNotPublishAnUncommittedSession()
    {
        await using var hub = CreateHub("Admin");
        var updates = ListenForSessionUpdates(hub);
        await hub.StartAsync();
        await hub.InvokeAsync("JoinSessionsGroup");
        var session = await StartAsync(new StartSessionRequest(CartId));
        await ReadUpdateAsync(updates);

        Assert.Equal(HttpStatusCode.Conflict,
            (await _client.PostAsJsonAsync("/api/v1/sessions", new StartSessionRequest(CartId))).StatusCode);
        _factory.SimulateSessionWriteRace = true;
        var movement = CreateScanRequest(session.SessionId);
        Assert.Equal(HttpStatusCode.Conflict,
            (await _client.PostAsJsonAsync($"/api/v1/sessions/{session.SessionId}/movements", movement)).StatusCode);
        await _factory.InDatabaseAsync(async db => Assert.Empty(await db.SessionItems.ToListAsync()));

        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsJsonAsync($"/api/v1/sessions/{session.SessionId}/movements", movement)).StatusCode);
        var added = await ReadUpdateAsync(updates);
        Assert.Equal(100, added.TotalMinor);
        Assert.Single(added.Items);

        _factory.SimulateSessionWriteRace = true;
        Assert.Equal(HttpStatusCode.Conflict,
            (await _client.PostAsJsonAsync($"/api/v1/sessions/{session.SessionId}/close", new CloseSessionRequest())).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsJsonAsync($"/api/v1/sessions/{session.SessionId}/close", new CloseSessionRequest())).StatusCode);
        Assert.Equal("closed", (await ReadUpdateAsync(updates)).Status);
        Assert.False(updates.Reader.TryRead(out _));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("Customer", false)]
    [InlineData("Staff", true)]
    [InlineData("Admin", true)]
    public async Task AllSessionsSubscriptionRequiresStaffOrAdmin(string? role, bool allowed)
    {
        await using var hub = CreateHub(role);
        await hub.StartAsync();
        if (allowed)
        {
            await hub.InvokeAsync("JoinSessionsGroup");
            await hub.InvokeAsync("LeaveSessionsGroup");
        }
        else
        {
            await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("JoinSessionsGroup"));
        }
    }

    private async Task AddOtherCartAsync()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            db.Carts.Add(new SARE.Domain.Cart.Cart
            {
                Id = "C-OTHER",
                TokenHash = TokenHasher.HashToken(CartToken),
                BatteryPct = 90
            });
            await db.SaveChangesAsync();
        });
    }

    [Fact]
    public async Task CartWithoutAConfiguredTokenDoesNotExposeSessionUpdates()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            db.Carts.Add(new SARE.Domain.Cart.Cart { Id = "UNPROVISIONED" });
            await db.SaveChangesAsync();
        });
        await using var hub = CreateHub();
        await hub.StartAsync();
        await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("JoinCartGroup", "UNPROVISIONED", ""));
    }

    private static Channel<CartSummaryResponse> ListenForSessionUpdates(HubConnection hub)
    {
        var updates = Channel.CreateUnbounded<CartSummaryResponse>();
        hub.On<CartSummaryResponse>("SessionUpdated", session => { updates.Writer.TryWrite(session); });
        return updates;
    }

    private static Task<CartSummaryResponse> ReadUpdateAsync(Channel<CartSummaryResponse> updates)
    {
        return updates.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task StartMovementSummaryAndCheckoutShareOneLifecycle()
    {
        var started = await StartAsync(new StartSessionRequest(CartId, "NFC-TEST"));
        Assert.Equal(_userId, started.UserId);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync("/api/v1/sessions", new StartSessionRequest(CartId))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/api/v1/carts/{CartId}/session")).StatusCode);
        var added = await _client.PostAsJsonAsync($"/api/v1/sessions/{started.SessionId}/movements", CreateScanRequest(started.SessionId));
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        var summary = (await _client.GetFromJsonAsync<CartSummaryResponse>($"/api/v1/sessions/{started.SessionId}"))!;
        Assert.Equal(100, summary.TotalMinor); Assert.Equal("منتج", Assert.Single(summary.Items).NameAr);
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.ProductVariants.SingleAsync()).PriceMinor = 999;
            await db.SaveChangesAsync();
        });
        var close = await _client.PostAsync($"/api/v1/sessions/{started.SessionId}/checkout", null);
        Assert.Equal(HttpStatusCode.OK, close.StatusCode);
        Assert.Equal(100, (await close.Content.ReadFromJsonAsync<CheckoutResponseDto>())!.TotalPaidMinor);
        Assert.Equal("closed", (await _client.GetFromJsonAsync<CartSummaryResponse>($"/api/v1/sessions/{started.SessionId}"))!.Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/v1/carts/{CartId}/session")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync($"/api/v1/sessions/{started.SessionId}/close", new CloseSessionRequest())).StatusCode);
        await _factory.InDatabaseAsync(async db =>
        {
            Assert.Equal(100, (await db.SessionItems.SingleAsync()).UnitPriceMinor);
            Assert.Equal(CartItemOutcome.Accepted, (await db.CartMovementItems.SingleAsync()).Outcome);
        });
    }

    [Fact]
    public async Task UserIdStartCanBeClosedAndRemovedDuplicateRoutesReturnNotFound()
    {
        var response = await _client.PostAsJsonAsync("/api/v1/sessions", new StartSessionRequest(CartId, UserId: _userId));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var session = (await response.Content.ReadFromJsonAsync<CartSummaryResponse>())!;
        Assert.Equal(_userId, (await _client.GetFromJsonAsync<CartSummaryResponse>($"/api/v1/sessions/{session.SessionId}"))!.UserId);
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsJsonAsync($"/api/v1/sessions/{session.SessionId}/close", new CloseSessionRequest(Reason: CloseReason.Abandoned))).StatusCode);
        Assert.Equal("abandoned", (await _client.GetFromJsonAsync<CartSummaryResponse>($"/api/v1/sessions/{session.SessionId}"))!.Status);

        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsJsonAsync("/api/cart/session/start", new { cartId = CartId })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/cart/{session.SessionId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/cart/active/{CartId}")).StatusCode);
    }

    [Fact]
    public async Task LowBatteryAllowsCurrentShopperToFinishThenDisablesTheCart()
    {
        Assert.Equal(300, (await TelemetryAsync(90)).NextReportIntervalSeconds);
        var started = await StartAsync(new StartSessionRequest(CartId));
        Assert.Equal(120, (await TelemetryAsync(80)).NextReportIntervalSeconds);
        var low = await TelemetryAsync(8);
        Assert.Equal("active", low.Status); Assert.Equal(60, low.NextReportIntervalSeconds);
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/v1/sessions/{started.SessionId}/checkout", null)).StatusCode);
        await _factory.InDatabaseAsync(async db => Assert.Equal(CartStatus.Disabled, (await db.Carts.SingleAsync()).Status));
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync("/api/v1/sessions", new StartSessionRequest(CartId))).StatusCode);
    }

    [Fact]
    public async Task IdleCriticalBatteryDisablesCartAndExplicitStatusCanReenableAfterCharging()
    {
        Assert.Equal("disabled", (await TelemetryAsync(9)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _client.PatchAsJsonAsync($"/api/v1/carts/{CartId}/telemetry", new UpdateCartTelemetryRequest(95, "v2", CartStatus.Active))).StatusCode);
        await StartAsync(new StartSessionRequest(CartId));
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PatchAsJsonAsync($"/api/v1/carts/{CartId}/telemetry", new UpdateCartTelemetryRequest(101, null))).StatusCode);
    }

    [Fact]
    public async Task TelemetryVerifiesTheExistingHardwareTokenContract()
    {
        var session = await StartAsync(new StartSessionRequest(CartId));
        _client.DefaultRequestHeaders.Remove("X-Cart-Token");
        foreach (var token in new[] { "wrong", "" })
        {
            _client.DefaultRequestHeaders.Remove("X-Cart-Token"); _client.DefaultRequestHeaders.Add("X-Cart-Token", token);
            Assert.Equal(HttpStatusCode.Unauthorized, (await _client.PatchAsJsonAsync($"/api/v1/carts/{CartId}/telemetry", new UpdateCartTelemetryRequest(90, null))).StatusCode);
        }
        _client.DefaultRequestHeaders.Remove("X-Cart-Token");
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken("Customer"));
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.GetAsync($"/api/v1/sessions/{session.SessionId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.GetAsync($"/api/v1/carts/{CartId}/session")).StatusCode);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken("Staff"));
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/api/v1/sessions/{session.SessionId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/api/v1/carts/{CartId}/session")).StatusCode);
    }

    [Fact]
    public async Task KnownIdentityIsAcceptedWhileUnexplainedMassIsPendingAndUnavailableScansAreRejected()
    {
        var session = await StartAsync(new StartSessionRequest(CartId));
        var now = DateTime.UtcNow;
        var mismatch = new CartMovementRequest(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), now, now,
            [new(CartItemAction.Enter, "ITEM-1", Confidence: 0.99f)], new(0, 100, true));
        var response = await _client.PostAsJsonAsync($"/api/v1/sessions/{session.SessionId}/movements", mismatch);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("UNIDENTIFIED_WEIGHT", (await response.Content.ReadFromJsonAsync<CartMovementResult>())!.Movement.ReasonCode);
        await _factory.InDatabaseAsync(async db =>
        {
            Assert.Single(await db.SessionItems.ToListAsync());
            Assert.Equal(CartItemOutcome.Accepted, (await db.CartMovementItems.SingleAsync()).Outcome);
            (await db.Products.SingleAsync()).IsActive = false;
            await db.SaveChangesAsync();
        });
        var unavailable = await _client.PostAsJsonAsync($"/api/v1/sessions/{session.SessionId}/movements", CreateScanRequest(session.SessionId) with { Sequence = 2 });
        Assert.Equal("PRODUCT_UNAVAILABLE", Assert.Single((await unavailable.Content.ReadFromJsonAsync<CartMovementResult>())!.Movement.Items).ReasonCode);
        Assert.Equal(100, (await _client.GetFromJsonAsync<CartSummaryResponse>($"/api/v1/sessions/{session.SessionId}"))!.TotalMinor);
    }
    [Fact]
    public async Task SessionRequestValidationIsPreservedAcrossMergedDtos()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync("/api/v1/sessions", new StartSessionRequest(CartId, "NFC-TEST", _userId))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsJsonAsync("/api/v1/sessions", new StartSessionRequest("missing"))).StatusCode);
        var started = await StartAsync(new StartSessionRequest(CartId));
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync($"/api/v1/sessions/{started.SessionId}/close", new CloseSessionRequest(Reason: (CloseReason)999))).StatusCode);
    }

    [Fact]
    public async Task CartReceivesOnlySessionUpdatedForSessionChangesAndKeepsCheckoutSuccess()
    {
        await using var hub = CreateHub();
        var updates = ListenForSessionUpdates(hub);
        var obsoleteEvents = Channel.CreateUnbounded<string>();
        foreach (var eventName in new[] { "SessionStarted", "SessionClosed", "LowBatteryWarning" })
        {
            hub.On<JsonElement>(eventName, _ => { obsoleteEvents.Writer.TryWrite(eventName); });
        }
        var checkoutEvent = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On<JsonElement>("CheckoutSuccess", value => checkoutEvent.TrySetResult(value));
        await hub.StartAsync();
        await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("JoinCartGroup", CartId, "wrong"));
        await hub.InvokeAsync("JoinCartGroup", CartId, CartToken);
        var session = await StartAsync(new StartSessionRequest(CartId));
        var started = await ReadUpdateAsync(updates);
        Assert.Equal(session.SessionId, started.SessionId);
        Assert.Equal("open", started.Status);
        Assert.Empty(started.Items);
        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsJsonAsync($"/api/v1/sessions/{session.SessionId}/movements", CreateScanRequest(session.SessionId))).StatusCode);
        var firstUpdate = await ReadUpdateAsync(updates);
        Assert.Equal(session.SessionId, firstUpdate.SessionId);
        Assert.Equal(CartId, firstUpdate.CartId);
        Assert.Equal(100, firstUpdate.TotalMinor);
        Assert.Equal(1, firstUpdate.ItemsCount);
        Assert.Equal(_variantId, Assert.Single(firstUpdate.Items).VariantId);

        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsJsonAsync($"/api/v1/sessions/{session.SessionId}/movements", CreateScanRequest(session.SessionId))).StatusCode);
        var secondUpdate = await ReadUpdateAsync(updates);
        Assert.Equal(200, secondUpdate.TotalMinor);
        Assert.Equal(2, secondUpdate.ItemsCount);
        Assert.Equal(2, secondUpdate.Items.Count);
        Assert.All(secondUpdate.Items, item => Assert.Equal("منتج", item.NameAr));
        var current = await _client.GetFromJsonAsync<CartSummaryResponse>($"/api/v1/sessions/{session.SessionId}");
        Assert.Equal(JsonSerializer.Serialize(current), JsonSerializer.Serialize(secondUpdate));
        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsync($"/api/v1/sessions/{session.SessionId}/checkout", null)).StatusCode);
        var closed = await ReadUpdateAsync(updates);
        Assert.Equal("closed", closed.Status);
        Assert.Equal(200, closed.TotalMinor);
        Assert.Equal(2, closed.Items.Count);
        var checkout = await checkoutEvent.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(session.SessionId, checkout.GetProperty("sessionId").GetGuid());
        Assert.Equal(200, checkout.GetProperty("totalPaidMinor").GetInt32());
        Assert.False(obsoleteEvents.Reader.TryRead(out _));
        Assert.False(updates.Reader.TryRead(out _));
    }

    private HubConnection CreateHub(string? role = null) => new HubConnectionBuilder()
        .WithUrl("http://localhost/hubs/cart", options =>
        {
            options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
            options.Transports = HttpTransportType.LongPolling;
            if (role is not null) options.AccessTokenProvider = () => Task.FromResult<string?>(_factory.CreateToken(role));
        }).Build();

    [Fact]
    public async Task FailedCloseRollsBackCartAndSessionTogether()
    {
        var session = await StartAsync(new StartSessionRequest(CartId));
        await TelemetryAsync(8);
        _factory.SimulateSessionWriteRace = true;
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync($"/api/v1/sessions/{session.SessionId}/close", new CloseSessionRequest())).StatusCode);
        await _factory.InDatabaseAsync(async db =>
        {
            Assert.Equal(SessionStatus.Open, (await db.Sessions.SingleAsync()).Status);
            Assert.Equal(CartStatus.Active, (await db.Carts.SingleAsync()).Status);
        });
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsJsonAsync($"/api/v1/sessions/{session.SessionId}/close", new CloseSessionRequest())).StatusCode);
    }

    [Fact]
    public async Task ManualCloseRejectsPaidReasonAndOverridesSpoofedClosedByUserIdFromJwt()
    {
        var session = await StartAsync(new StartSessionRequest(CartId));

        // Manual close must NEVER allow marking an unpaid session as CloseReason.Paid.
        var paidAttempt = await _client.PostAsJsonAsync(
            $"/api/v1/sessions/{session.SessionId}/close",
            new CloseSessionRequest(ClosedByUserId: _userId, Reason: CloseReason.Paid));
        Assert.Equal(HttpStatusCode.BadRequest, paidAttempt.StatusCode);

        // Spoofed ClosedByUserId in body is ignored; JWT subject (_adminId) is recorded instead.
        var validClose = await _client.PostAsJsonAsync(
            $"/api/v1/sessions/{session.SessionId}/close",
            new CloseSessionRequest(ClosedByUserId: _userId, Reason: CloseReason.StaffClosed));
        Assert.Equal(HttpStatusCode.OK, validClose.StatusCode);
        var closed = (await validClose.Content.ReadFromJsonAsync<CartSummaryResponse>())!;
        Assert.Equal("closed", closed.Status);
        Assert.Equal("staff_closed", closed.CloseReason);
        Assert.Equal(_adminId, closed.ClosedByUserId);
    }

    [Fact]
    public async Task CloseSessionKeepsHealthyCartActiveAndDisablesOnlyLowBatteryCart()
    {
        // Healthy battery (90%): close succeeds and cart remains Active without triggering a cart-disable write.
        var healthySession = await StartAsync(new StartSessionRequest(CartId));
        var closeHealthy = await _client.PostAsJsonAsync($"/api/v1/sessions/{healthySession.SessionId}/close", new CloseSessionRequest());
        Assert.Equal(HttpStatusCode.OK, closeHealthy.StatusCode);
        await _factory.InDatabaseAsync(async db =>
            Assert.Equal(CartStatus.Active, (await db.Carts.SingleAsync(c => c.Id == CartId)).Status));

        // Low battery (10% <= threshold): close transitions cart to Disabled.
        var lowSession = await StartAsync(new StartSessionRequest(CartId));
        await TelemetryAsync(10);
        var closeLow = await _client.PostAsJsonAsync($"/api/v1/sessions/{lowSession.SessionId}/close", new CloseSessionRequest());
        Assert.Equal(HttpStatusCode.OK, closeLow.StatusCode);
        await _factory.InDatabaseAsync(async db =>
            Assert.Equal(CartStatus.Disabled, (await db.Carts.SingleAsync(c => c.Id == CartId)).Status));
    }

    [Fact]
    public async Task StartSessionTrimsLeadingAndTrailingWhitespaceFromNfcUid()
    {
        var started = await StartAsync(new StartSessionRequest(CartId, NfcUid: "  NFC-TEST\r\n "));
        Assert.Equal(_userId, started.UserId);
        Assert.Equal("Customer", started.UserName);
    }

    [Fact]
    public async Task CartHubReturnsDetailedFieldErrorsForApplicationValidationExceptions()
    {
        await using var hub = CreateHub();
        await hub.StartAsync();
        await hub.InvokeAsync("JoinCartGroup", CartId, CartToken);

        var ex = await Assert.ThrowsAsync<HubException>(() =>
            hub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest(new string('X', 65))));
        Assert.Contains("VALIDATION_FAILED", ex.Message);
        Assert.DoesNotContain("One or more validation errors occurred.", ex.Message);
    }

    [Fact]
    public async Task RotateCartTokenEvictsActiveSignalRConnectionFromBroadcastGroups()
    {
        await using var hub = CreateHub();
        var updates = ListenForSessionUpdates(hub);
        await hub.StartAsync();
        await hub.InvokeAsync("JoinCartGroup", CartId, CartToken);

        // Admin rotates the cart token while the old device connection stays open.
        var rotateResp = await _client.PostAsync($"/api/v1/carts/{CartId}/rotate-token", null);
        Assert.Equal(HttpStatusCode.OK, rotateResp.StatusCode);

        // Starting a new session must NOT broadcast SessionUpdated to the evicted device connection.
        await StartAsync(new StartSessionRequest(CartId));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => updates.Reader.ReadAsync(cts.Token).AsTask());

        // Sending any cart command on the revoked connection must fail with INVALID_CART_TOKEN.
        var hubEx = await Assert.ThrowsAsync<HubException>(() =>
            hub.InvokeAsync<CartTelemetryResponse>("UpdateCartTelemetry", new UpdateCartTelemetryRequest(85, "1.0.0")));
        Assert.Contains("INVALID_CART_TOKEN", hubEx.Message);
    }

    [Fact]
    public async Task SessionVersionIsMicrosecondAlignedAndStrictlyMonotonicUnderFrozenClock()
    {
        // Frozen clock with non-microsecond ticks (Ticks % 10 == 7).
        var frozen = new DateTimeOffset(new DateTime(2026, 6, 15, 10, 0, 0, DateTimeKind.Utc).AddTicks(7));
        await using var frozenFactory = new CatalogApiFactory { TimeProviderOverride = new FrozenClock(frozen) };
        using var client = frozenFactory.CreateClient();
        var adminId = Guid.NewGuid();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            frozenFactory.CreateToken(UserRoles.Admin, subject: adminId.ToString()));

        await frozenFactory.InDatabaseAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            db.Carts.Add(new Cart { Id = "FROZEN-CART", TokenHash = TokenHasher.HashToken(CartToken), BatteryPct = 90 });
            db.Users.Add(new User { Id = adminId, Name = "Admin", UserName = "admin-frozen" });
            var category = new Category { Id = Guid.NewGuid(), NameAr = "تصنيف", NameEn = "Category" };
            var product = new Product { Id = Guid.NewGuid(), CategoryId = category.Id, NameAr = "منتج", NameEn = "Product" };
            db.Categories.Add(category);
            db.Products.Add(product);
            db.ProductVariants.Add(new ProductVariant
            {
                Id = Guid.NewGuid(), ProductId = product.Id, Barcode = "ITEM-1", PriceMinor = 100, WeightG = 50
            });
            await db.SaveChangesAsync();
        });

        var startResp = await client.PostAsJsonAsync("/api/v1/sessions", new StartSessionRequest("FROZEN-CART"));
        Assert.Equal(HttpStatusCode.Created, startResp.StatusCode);
        var s0 = (await startResp.Content.ReadFromJsonAsync<CartSummaryResponse>())!;
        Assert.Equal(0, s0.UpdatedAt.Ticks % 10);

        var scanTime = frozen.UtcDateTime;
        var m1Resp = await client.PostAsJsonAsync($"/api/v1/sessions/{s0.SessionId}/movements",
            new CartMovementRequest(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), scanTime, scanTime,
                [new(CartItemAction.Scan, "ITEM-1", CartItemSource.Scanner)]));
        Assert.Equal(HttpStatusCode.OK, m1Resp.StatusCode);
        var s1 = (await m1Resp.Content.ReadFromJsonAsync<CartMovementResult>())!.Session;
        Assert.Equal(0, s1.UpdatedAt.Ticks % 10);
        Assert.True(long.Parse(s1.Version) > long.Parse(s0.Version));

        var m2Resp = await client.PostAsJsonAsync($"/api/v1/sessions/{s0.SessionId}/movements",
            new CartMovementRequest(Guid.NewGuid(), Guid.NewGuid(), 2, Guid.NewGuid(), scanTime, scanTime,
                [new(CartItemAction.Scan, "ITEM-1", CartItemSource.Scanner)]));
        Assert.Equal(HttpStatusCode.OK, m2Resp.StatusCode);
        var s2 = (await m2Resp.Content.ReadFromJsonAsync<CartMovementResult>())!.Session;
        Assert.Equal(0, s2.UpdatedAt.Ticks % 10);
        Assert.True(long.Parse(s2.Version) > long.Parse(s1.Version));

        var closeResp = await client.PostAsJsonAsync($"/api/v1/sessions/{s0.SessionId}/close", new CloseSessionRequest());
        Assert.Equal(HttpStatusCode.OK, closeResp.StatusCode);
        var s3 = (await closeResp.Content.ReadFromJsonAsync<CartSummaryResponse>())!;
        Assert.Equal(0, s3.UpdatedAt.Ticks % 10);
        Assert.True(long.Parse(s3.Version) > long.Parse(s2.Version));
    }

    private sealed class FrozenClock(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    [Fact]
    public async Task CartConnectionRegistryRemainsAtomicUnderConcurrentTrackUntrackAndDrain()
    {
        var registry = new CartConnectionRegistry();
        const int workers = 8;
        const int iterations = 250;

        var tasks = Enumerable.Range(0, workers).Select(worker => Task.Run(() =>
        {
            for (var i = 0; i < iterations; i++)
            {
                var conn = $"conn-{worker}-{i}";
                registry.Track("CART-X", conn);
                if (i % 3 == 0) registry.Track("CART-Y", conn);
                if (i % 5 == 0) registry.Untrack(conn);
                if (i % 7 == 0) _ = registry.DrainCart("CART-X");
            }
        }));
        await Task.WhenAll(tasks);

        // Final track + drain must always observe the newly tracked connection cleanly with zero orphaned state.
        registry.Track("CART-X", "final-conn");
        var drained = registry.DrainCart("CART-X");
        Assert.Contains("final-conn", drained);
        Assert.Empty(registry.DrainCart("CART-X"));
    }

    [Fact]
    public async Task GetTokenHashNoTrackingBypassesTrackedIdentityMapAndLeaveSessionsGroupEvictsRevokedCart()
    {
        // Part 1: Verify GetTokenHashNoTrackingAsync reads updated DB TokenHash even when GetByIdAsync cached the old tracked Cart.
        using (var scope = _factory.Services.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<ICartRepository>();
            var tracked = (await repo.GetByIdAsync(CartId))!;
            var oldHash = tracked.TokenHash;

            var rotateResp = await _client.PostAsync($"/api/v1/carts/{CartId}/rotate-token", null);
            Assert.Equal(HttpStatusCode.OK, rotateResp.StatusCode);

            var freshHash = await repo.GetTokenHashNoTrackingAsync(CartId);
            Assert.NotNull(freshHash);
            Assert.NotEqual(oldHash, freshHash);
        }

        // Part 2: Staff+Cart connection joins both groups, token rotates while in SessionAdmins, then LeaveSessionsGroup evicts it.
        var latestRotate = await _client.PostAsync($"/api/v1/carts/{CartId}/rotate-token", null);
        Assert.Equal(HttpStatusCode.OK, latestRotate.StatusCode);
        var rotated = (await latestRotate.Content.ReadFromJsonAsync<CartTokenRotationResponse>())!;

        await using var staffCartHub = CreateHub(role: "Admin");
        var updates = ListenForSessionUpdates(staffCartHub);
        await staffCartHub.StartAsync();
        await staffCartHub.InvokeAsync("JoinCartGroup", CartId, rotated.HardwareToken);
        await staffCartHub.InvokeAsync("JoinSessionsGroup");

        // Rotate again while connection is in SessionAdmins, then leave SessionAdmins -> must evict instead of re-adding SessionCartGroup!
        var secondRotate = await _client.PostAsync($"/api/v1/carts/{CartId}/rotate-token", null);
        Assert.Equal(HttpStatusCode.OK, secondRotate.StatusCode);
        await staffCartHub.InvokeAsync("LeaveSessionsGroup");

        await StartAsync(new StartSessionRequest(CartId));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => updates.Reader.ReadAsync(cts.Token).AsTask());
    }

    private async Task<CartSummaryResponse> StartAsync(StartSessionRequest request)
    {
        var response = await _client.PostAsJsonAsync("/api/v1/sessions", request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CartSummaryResponse>())!;
    }
    private async Task<CartTelemetryResponse> TelemetryAsync(short battery)
    {
        var response = await _client.PatchAsJsonAsync($"/api/v1/carts/{CartId}/telemetry", new UpdateCartTelemetryRequest(battery, null));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CartTelemetryResponse>())!;
    }
    private readonly Dictionary<Guid, int> _movementSequences = new();
    private CartMovementRequest CreateScanRequest(Guid sessionId)
    {
        var sequence = _movementSequences.GetValueOrDefault(sessionId) + 1;
        _movementSequences[sessionId] = sequence;
        var now = DateTime.UtcNow;
        return new(Guid.NewGuid(), Guid.NewGuid(), sequence, Guid.NewGuid(), now, now,
            [new(CartItemAction.Scan, "ITEM-1", CartItemSource.Scanner)]);
    }
}
