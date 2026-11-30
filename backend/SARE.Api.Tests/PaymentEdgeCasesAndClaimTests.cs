using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using SARE.Application.Common.Security;
using SARE.Application.DTOs.Cart;
using SARE.Application.DTOs.Payments;
using SARE.Domain.Catalog;
using SARE.Domain.Enums;
using SARE.Domain.Users;
using SARE.Infrastructure.Persistence;

namespace SARE.Api.Tests;

public sealed class PaymentEdgeCasesAndClaimTests : IAsyncLifetime
{
    private const string CartId = "EDGE-CART-01";
    private const string Token = "edge-cart-secret";
    private const string Barcode = "6223000444444";

    private readonly CatalogApiFactory _factory = new();
    private HttpClient _client = null!;
    private Guid _customerId;
    private Guid _otherCustomerId;
    private Guid _adminId;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient();
        _customerId = Guid.NewGuid();
        _otherCustomerId = Guid.NewGuid();
        _adminId = Guid.NewGuid();

        await _factory.InDatabaseAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            await DbInitializer.SeedDefaultPaymentMethodsAsync(db);

            db.Users.AddRange(
                new User { Id = _customerId, Name = "Omar", Email = "omar@sare.test", UserName = "omar@sare.test", IsActive = true },
                new User { Id = _otherCustomerId, Name = "Sara", Email = "sara@sare.test", UserName = "sara@sare.test", IsActive = true },
                new User { Id = _adminId, Name = "Admin", Email = "admin@sare.test", UserName = "admin@sare.test", IsActive = true });

            db.Carts.Add(new Domain.Cart.Cart { Id = CartId, TokenHash = TokenHasher.HashToken(Token), BatteryPct = 80 });

            var category = new Category { Id = Guid.NewGuid(), NameAr = "سناكس", NameEn = "Snacks" };
            var product = new Product { Id = Guid.NewGuid(), CategoryId = category.Id, NameAr = "بسكويت", NameEn = "Biscuits" };
            db.Categories.Add(category);
            db.Products.Add(product);
            db.ProductVariants.Add(new ProductVariant
            {
                Id = Guid.NewGuid(), ProductId = product.Id, Barcode = Barcode, PriceMinor = 6500, WeightG = 100, IsActive = true
            });
            await db.SaveChangesAsync();
        });
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task BasketModificationAutoCancelsPendingPaymentAndLateTransferFlagsNeedsReviewAndNeedsStaff()
    {
        await using var hub = CreateHub();
        await hub.StartAsync();
        await hub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", CartId, Token);
        var session = await hub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());

        // Empty cart cannot initiate payment
        var emptyEx = await Assert.ThrowsAsync<HubException>(() =>
            hub.InvokeAsync<PaymentInitiationResponse>("InitiatePayment", session.SessionId, new InitiatePaymentRequest("cash")));
        Assert.Contains("EMPTY_CART", emptyEx.Message);

        // Add first item (100g, 65 EGP)
        await AddItemAsync(hub, session.SessionId, seq: 1, beforeG: 0, afterG: 100);

        // Start InstaPay payment for 65 EGP
        var p1 = await hub.InvokeAsync<PaymentInitiationResponse>(
            "InitiatePayment", session.SessionId, new InitiatePaymentRequest("instapay", "insta-1"));
        Assert.Equal(PaymentStatus.Pending, p1.Payment.Status);
        var refCode = p1.Payment.ReferenceCode!;

        // Duplicate pending payment while one is active -> PAYMENT_ALREADY_PENDING
        var dupPendingEx = await Assert.ThrowsAsync<HubException>(() =>
            hub.InvokeAsync<PaymentInitiationResponse>("InitiatePayment", session.SessionId, new InitiatePaymentRequest("cash")));
        Assert.Contains("PAYMENT_ALREADY_PENDING", dupPendingEx.Message);

        // Shopper adds a second item (total becomes 130 EGP, 200g) -> automatically cancels pending InstaPay!
        var moveResult = await AddItemAsync(hub, session.SessionId, seq: 2, beforeG: 100, afterG: 200);
        Assert.Null(moveResult.Session.ActivePayment);
        Assert.Equal(PaymentStatus.Cancelled, moveResult.Session.LastPayment?.Status);

        // Late InstaPay transfer for old 65 EGP arrives with refCode -> MUST NOT close 130 EGP cart!
        // Instead flags payment NeedsReview and puts session into NeedsStaff!
        using var lateReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/payments/webhooks/transfer-inbox")
        {
            Content = JsonContent.Create(new TransferInboxRequest(
                "instapay", $"You received 65 EGP via InstaPay. Ref: {refCode}", "late-insta-1"))
        };
        lateReq.Headers.Add("X-Transfer-Secret", _factory.TransferInboxSecret);
        var lateResp = await _client.SendAsync(lateReq);
        Assert.Equal(HttpStatusCode.OK, lateResp.StatusCode);
        var lateResult = await lateResp.Content.ReadFromJsonAsync<TransferInboxResult>();
        Assert.Equal("matched_needs_review", lateResult!.Outcome);
        Assert.Equal(p1.Payment.Id, lateResult.MatchedPaymentId);

        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken(UserRoles.Admin, subject: _adminId.ToString()));
        var sessionState = await _client.GetFromJsonAsync<CartSummaryResponse>($"/api/v1/admin/sessions/{session.SessionId}");
        Assert.Equal("open", sessionState!.Status);
        Assert.Equal(BasketState.NeedsStaff, sessionState.BasketState);
        Assert.Equal("PAYMENT_NEEDS_REVIEW", sessionState.StaffRequestReason);

        // Admin views NeedsReview queue and resolves it
        var needsReview = await _client.GetFromJsonAsync<List<PaymentTransactionResponse>>("/api/v1/admin/payments/needs-review");
        Assert.Contains(needsReview!, tx => tx.Id == p1.Payment.Id && tx.Status == PaymentStatus.NeedsReview);

        var resolveResp = await _client.PostAsJsonAsync(
            $"/api/v1/admin/payments/{p1.Payment.Id}/resolve-review",
            new ResolveReviewPaymentRequest("Customer paid remaining 65 EGP at counter"));
        Assert.Equal(HttpStatusCode.OK, resolveResp.StatusCode);
        var resolved = await resolveResp.Content.ReadFromJsonAsync<PaymentTransactionResponse>();
        Assert.Equal("Customer paid remaining 65 EGP at counter", resolved!.ReviewNotes);
    }

    [Fact]
    public async Task LateTransferOnExpiredPaymentWithUnchangedBasketStillSettlesSmoothly()
    {
        await using var hub = CreateHub();
        await hub.StartAsync();
        await hub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", CartId, Token);
        var session = await hub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());
        await AddItemAsync(hub, session.SessionId, seq: 1, beforeG: 0, afterG: 100);

        var initiated = await hub.InvokeAsync<PaymentInitiationResponse>(
            "InitiatePayment", session.SessionId, new InitiatePaymentRequest("instapay"));

        // Force expiration in DB
        await _factory.InDatabaseAsync(async db =>
        {
            var tx = await db.PaymentTransactions.SingleAsync(t => t.Id == initiated.Payment.Id);
            tx.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-5);
            await db.SaveChangesAsync();
        });

        // Reading payment lazily transitions it to Expired
        var expired = await hub.InvokeAsync<PaymentTransactionResponse?>("GetSessionPayment", session.SessionId);
        Assert.Equal(PaymentStatus.Expired, expired!.Status);

        // Late InstaPay notification arrives with exact reference code while basket is still unchanged -> succeeds!
        using var lateReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/payments/webhooks/transfer-inbox")
        {
            Content = JsonContent.Create(new TransferInboxRequest(
                "instapay", $"InstaPay received EGP 65.00 Remarks {initiated.Payment.ReferenceCode}", "late-ok-1"))
        };
        lateReq.Headers.Add("X-Transfer-Secret", _factory.TransferInboxSecret);
        var resp = await _client.SendAsync(lateReq);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var result = await resp.Content.ReadFromJsonAsync<TransferInboxResult>();
        Assert.Equal("matched_settled", result!.Outcome);

        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken(UserRoles.Admin));
        var closed = await _client.GetFromJsonAsync<CartSummaryResponse>($"/api/v1/admin/sessions/{session.SessionId}");
        Assert.Equal("closed", closed!.Status);
        Assert.Equal("paid", closed.CloseReason);
    }

    [Fact]
    public async Task GuestSessionClaimedViaSignedQrCodeAllowsCustomerMobilePaymentAndMockQr()
    {
        await using var hub = CreateHub();
        await hub.StartAsync();
        await hub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", CartId, Token);
        var session = await hub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());
        await AddItemAsync(hub, session.SessionId, seq: 1, beforeG: 0, afterG: 100);

        // Generate signed QR claim code on cart
        var claim = await hub.InvokeAsync<SessionClaimCodeResponse>("CreateSessionClaimCode", session.SessionId);
        Assert.NotEmpty(claim.ClaimCode);

        // Tampered claim code rejected with 403
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken(UserRoles.Customer, subject: _customerId.ToString()));
        var tampered = await _client.PostAsJsonAsync($"/api/v1/sessions/{session.SessionId}/claim",
            new ClaimSessionRequest(claim.ClaimCode + "bad"));
        Assert.Equal(HttpStatusCode.Forbidden, tampered.StatusCode);

        // Valid claim code attaches customer
        var claimResp = await _client.PostAsJsonAsync($"/api/v1/sessions/{session.SessionId}/claim",
            new ClaimSessionRequest(claim.ClaimCode));
        Assert.Equal(HttpStatusCode.OK, claimResp.StatusCode);
        var claimedSession = await claimResp.Content.ReadFromJsonAsync<CartSummaryResponse>();
        Assert.Equal(_customerId, claimedSession!.UserId);

        // Different customer cannot pay or read this session -> 403
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken(UserRoles.Customer, subject: _otherCustomerId.ToString()));
        var forbidden = await _client.PostAsJsonAsync($"/api/v1/sessions/{session.SessionId}/payments",
            new InitiatePaymentRequest("mock_qr"));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        // Owner starts mock_qr payment from mobile, then completes via mock endpoint
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken(UserRoles.Customer, subject: _customerId.ToString()));
        var mobileInit = await _client.PostAsJsonAsync($"/api/v1/sessions/{session.SessionId}/payments",
            new InitiatePaymentRequest("mock_qr", "mobile-idem-1"));
        Assert.Equal(HttpStatusCode.OK, mobileInit.StatusCode);
        var initBody = await mobileInit.Content.ReadFromJsonAsync<PaymentInitiationResponse>();
        Assert.Equal(PaymentStatus.Pending, initBody!.Payment.Status);

        var completeResp = await _client.PostAsJsonAsync($"/api/v1/payments/mock/{initBody.Payment.Id}/complete",
            new StaffPaymentDecisionRequest("Demo pass"));
        Assert.Equal(HttpStatusCode.OK, completeResp.StatusCode);
        var completed = await completeResp.Content.ReadFromJsonAsync<PaymentTransactionResponse>();
        Assert.Equal(PaymentStatus.Succeeded, completed!.Status);

        var receipt = await _client.GetFromJsonAsync<PaymentReceiptResponse>($"/api/v1/payments/{completed.Id}/receipt");
        Assert.NotNull(receipt);
        Assert.Equal(6500, receipt.AmountMinor);
    }

    private HubConnection CreateHub() =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(_factory.Server.BaseAddress, "/hubs/cart"), options =>
            {
                options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
            })
            .Build();

    private static async Task<CartMovementResult> AddItemAsync(HubConnection hub, Guid sessionId, int seq, int beforeG, int afterG)
    {
        var now = DateTime.UtcNow;
        var req = new CartMovementRequest(
            Guid.NewGuid(), Guid.NewGuid(), seq, Guid.NewGuid(), now.AddSeconds(-2), now,
            [new CartMovementItemRequest(CartItemAction.Enter, Barcode, CartItemSource.Vision, 0.99f)],
            new BasketWeightDto(beforeG, afterG, true));
        return await hub.InvokeAsync<CartMovementResult>("ReportCartMovement", sessionId, req);
    }
}
