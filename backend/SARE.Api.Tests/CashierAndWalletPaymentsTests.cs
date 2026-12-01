    using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using SARE.Application.Common.Security;
using SARE.Application.DTOs.Cart;
using SARE.Application.DTOs.Payments;
using SARE.Domain.Catalog;
using SARE.Domain.Enums;
using SARE.Domain.Users;
using SARE.Infrastructure.Persistence;

namespace SARE.Api.Tests;

public sealed class CashierAndWalletPaymentsTests : IAsyncLifetime
{
    private const string CartId = "PAY-CART-01";
    private const string CartToken = "pay-cart-secret-token";
    private const string CustomerNfc = "NFC-WALLET-USER-01";
    private const string Barcode = "6223000111111";

    private readonly CatalogApiFactory _factory = new();
    private HttpClient _client = null!;
    private Guid _customerId;
    private Guid _staffId;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient();
        _customerId = Guid.NewGuid();
        _staffId = Guid.NewGuid();

        await _factory.InDatabaseAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            await DbInitializer.SeedDefaultPaymentMethodsAsync(db);

            db.Users.AddRange(
                new User { Id = _customerId, Name = "Ahmed Customer", Email = "ahmed@sare.test", UserName = "ahmed@sare.test", NfcUid = CustomerNfc, IsActive = true },
                new User { Id = _staffId, Name = "Mona Cashier", Email = "mona@sare.test", UserName = "mona@sare.test", IsActive = true });

            db.Carts.Add(new Domain.Cart.Cart
            {
                Id = CartId,
                TokenHash = TokenHasher.HashToken(CartToken),
                BatteryPct = 85
            });

            var category = new Category { Id = Guid.NewGuid(), NameAr = "معلبات", NameEn = "Canned" };
            var product = new Product { Id = Guid.NewGuid(), CategoryId = category.Id, NameAr = "تونة", NameEn = "Tuna" };
            db.Categories.Add(category);
            db.Products.Add(product);
            db.ProductVariants.Add(new ProductVariant
            {
                Id = Guid.NewGuid(), ProductId = product.Id, Barcode = Barcode, PriceMinor = 6500, WeightG = 180, IsActive = true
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
    public async Task CashierCashFlowOverSignalRAndHttpClosesSessionAsPaidWithReceipt()
    {
        var cashierEvents = Channel.CreateUnbounded<CashierQueueItemResponse>();
        var sessionEvents = Channel.CreateUnbounded<CartSummaryResponse>();
        var checkoutEvents = Channel.CreateUnbounded<string>();

        await using var cartHub = CreateHub();
        cartHub.On<CartSummaryResponse>("SessionUpdated", s => sessionEvents.Writer.TryWrite(s));
        cartHub.On<object>("CheckoutSuccess", _ => checkoutEvents.Writer.TryWrite("ok"));
        await cartHub.StartAsync();

        await using var staffHub = CreateHub(_factory.CreateToken(UserRoles.Staff, subject: _staffId.ToString()));
        staffHub.On<CashierQueueItemResponse>("CashierPaymentUpdated", e => cashierEvents.Writer.TryWrite(e));
        await staffHub.StartAsync();
        await staffHub.InvokeAsync("JoinCashierQueueGroup");

        await cartHub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", CartId, CartToken);
        var session = await cartHub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());
        await AddOneItemAsync(cartHub, session.SessionId, sequence: 1);

        // Guest kiosk methods: wallet is ineligible, cash/pos are eligible
        var methods = await cartHub.InvokeAsync<AvailablePaymentMethodsResponse>("GetPaymentMethods", session.SessionId);
        var walletMethod = methods.Methods.Single(m => m.Code == "wallet");
        Assert.False(walletMethod.IsEligibleForCurrentContext);
        Assert.Equal("AUTHENTICATION_REQUIRED", walletMethod.IneligibleReason);

        // Initiate cash payment
        var initiated = await cartHub.InvokeAsync<PaymentInitiationResponse>(
            "InitiatePayment",
            session.SessionId,
            new InitiatePaymentRequest("cash", IdempotencyKey: "cash-idem-1"));

        Assert.Equal(PaymentStatus.Pending, initiated.Payment.Status);
        Assert.Equal(6500, initiated.Payment.AmountMinor);
        Assert.Equal(PaymentActionType.CashierCode, initiated.Payment.ActionType);
        Assert.NotNull(initiated.Payment.ReferenceCode);
        Assert.StartsWith("SARE-", initiated.Payment.ReferenceCode);
        Assert.NotNull(initiated.Session.ActivePayment);

        // Staff receives real-time cashier queue notification
        var queued = await ReadWithTimeoutAsync(cashierEvents.Reader);
        Assert.Equal(initiated.Payment.Id, queued.PaymentId);
        Assert.Equal(PaymentStatus.Pending, queued.Status);
        Assert.Equal(CartId, queued.CartId);

        // Staff looks up by reference code & confirms via HTTP
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken(UserRoles.Staff, subject: _staffId.ToString()));
        var byRef = await _client.GetFromJsonAsync<CashierQueueItemResponse>($"/api/v1/payments/by-reference/{initiated.Payment.ReferenceCode}");
        Assert.NotNull(byRef);
        Assert.Equal(initiated.Payment.Id, byRef.PaymentId);

        var confirmResponse = await _client.PostAsJsonAsync(
            $"/api/v1/payments/{initiated.Payment.Id}/confirm",
            new StaffPaymentDecisionRequest("Cash received"));
        Assert.Equal(HttpStatusCode.OK, confirmResponse.StatusCode);
        var confirmed = await confirmResponse.Content.ReadFromJsonAsync<PaymentTransactionResponse>();
        Assert.NotNull(confirmed);
        Assert.Equal(PaymentStatus.Succeeded, confirmed.Status);
        Assert.Equal(PaymentVerificationSource.CashierManual, confirmed.VerificationSource);
        Assert.Equal(_staffId, confirmed.ConfirmedByUserId);
        Assert.NotNull(confirmed.ReceiptNumber);

        // Cart receives CheckoutSuccess + SessionUpdated (closed / paid)
        Assert.Equal("ok", await ReadWithTimeoutAsync(checkoutEvents.Reader));
        CartSummaryResponse? closedSummary = null;
        while (sessionEvents.Reader.TryRead(out var s))
        {
            if (s.Status == "closed") closedSummary = s;
        }
        closedSummary ??= await ReadWithTimeoutAsync(sessionEvents.Reader);
        Assert.Equal("closed", closedSummary.Status);
        Assert.Equal("paid", closedSummary.CloseReason);
        Assert.Null(closedSummary.ActivePayment);
        Assert.Equal(PaymentStatus.Succeeded, closedSummary.LastPayment?.Status);

        // Receipt endpoint returns full itemized receipt
        var receipt = await _client.GetFromJsonAsync<PaymentReceiptResponse>($"/api/v1/payments/{confirmed.Id}/receipt");
        Assert.NotNull(receipt);
        Assert.Equal(confirmed.ReceiptNumber, receipt.ReceiptNumber);
        Assert.Equal(6500, receipt.AmountMinor);
        Assert.Single(receipt.Items);
    }

    [Fact]
    public async Task InAppWalletSupportsCashTopUpTransferTopUpAndOneTapCheckout()
    {
        var staffToken = _factory.CreateToken(UserRoles.Staff, subject: _staffId.ToString());
        var customerToken = _factory.CreateToken(UserRoles.Customer, subject: _customerId.ToString());

        // 1. Staff cash top-up of 50 EGP (5000 minor) with idempotency
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", staffToken);
        var topUp1 = await _client.PostAsJsonAsync($"/api/v1/wallets/{_customerId}/topup",
            new AdminWalletTopUpRequest(5000, "wallet-cash-1", "Initial cash deposit"));
        Assert.Equal(HttpStatusCode.OK, topUp1.StatusCode);
        var walletAfter1 = await topUp1.Content.ReadFromJsonAsync<WalletResponse>();
        Assert.Equal(5000, walletAfter1!.BalanceMinor);
        Assert.Single(walletAfter1.RecentEntries);

        // Idempotent replay does NOT double-credit
        var replay = await _client.PostAsJsonAsync($"/api/v1/wallets/{_customerId}/topup",
            new AdminWalletTopUpRequest(5000, "wallet-cash-1", "Initial cash deposit"));
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(5000, (await replay.Content.ReadFromJsonAsync<WalletResponse>())!.BalanceMinor);

        // Reusing same key with different amount -> 409
        var conflict = await _client.PostAsJsonAsync($"/api/v1/wallets/{_customerId}/topup",
            new AdminWalletTopUpRequest(9000, "wallet-cash-1"));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        // 2. Customer starts NFC session and adds 65 EGP item; wallet has only 50 EGP -> INSUFFICIENT_WALLET_BALANCE
        await using var cartHub = CreateHub();
        await cartHub.StartAsync();
        await cartHub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", CartId, CartToken);
        var session = await cartHub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest(CustomerNfc));
        await AddOneItemAsync(cartHub, session.SessionId, sequence: 1);

        var insufficientEx = await Assert.ThrowsAsync<HubException>(() =>
            cartHub.InvokeAsync<PaymentInitiationResponse>("InitiatePayment", session.SessionId, new InitiatePaymentRequest("wallet")));
        Assert.Contains("INSUFFICIENT_WALLET_BALANCE", insufficientEx.Message);

        // 3. Customer tops up 30 EGP (3000 minor) via InstaPay and Transfer Inbox auto-credits wallet -> balance 80 EGP
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", customerToken);
        var topUpTxResp = await _client.PostAsJsonAsync("/api/v1/wallets/me/topup",
            new WalletTopUpRequest("instapay", 3000, "instapay-topup-1"));
        Assert.Equal(HttpStatusCode.OK, topUpTxResp.StatusCode);
        var topUpTx = await topUpTxResp.Content.ReadFromJsonAsync<PaymentTransactionResponse>();
        Assert.Equal(PaymentStatus.Pending, topUpTx!.Status);
        Assert.NotNull(topUpTx.ReferenceCode);

        using var inboxReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/payments/webhooks/transfer-inbox")
        {
            Content = JsonContent.Create(new TransferInboxRequest(
                "instapay",
                $"You received EGP 30.00 via InstaPay. Ref: {topUpTx.ReferenceCode}",
                "instapay-evt-topup-1"))
        };
        inboxReq.Headers.Add("X-Transfer-Secret", _factory.TransferInboxSecret);
        var inboxResp = await _client.SendAsync(inboxReq);
        Assert.Equal(HttpStatusCode.OK, inboxResp.StatusCode);
        var inboxResult = await inboxResp.Content.ReadFromJsonAsync<TransferInboxResult>();
        Assert.Equal("matched_settled", inboxResult!.Outcome);
        Assert.Equal(topUpTx.Id, inboxResult.MatchedPaymentId);

        // 4. Customer pays 65 EGP session in 1 instant tap via Wallet -> remaining balance 15 EGP (1500 minor)
        var paid = await cartHub.InvokeAsync<PaymentInitiationResponse>(
            "InitiatePayment", session.SessionId, new InitiatePaymentRequest("wallet", "wallet-pay-1"));
        Assert.Equal(PaymentStatus.Succeeded, paid.Payment.Status);
        Assert.Equal(PaymentVerificationSource.Instant, paid.Payment.VerificationSource);
        Assert.Equal("closed", paid.Session.Status);
        Assert.Equal("paid", paid.Session.CloseReason);

        var finalWallet = await _client.GetFromJsonAsync<WalletResponse>("/api/v1/wallets/me");
        Assert.NotNull(finalWallet);
        Assert.Equal(1500, finalWallet.BalanceMinor);
        Assert.Equal(3, finalWallet.RecentEntries.Count);
        Assert.Equal(WalletLedgerEntryType.SessionPayment, finalWallet.RecentEntries[0].EntryType);
        Assert.Equal(-6500, finalWallet.RecentEntries[0].AmountDeltaMinor);
    }

    [Fact]
    public async Task InstantPaymentBroadcastsCartUpdatedAndClosingSessionNotifiesCashierQueue()
    {
        var cartUpdates = Channel.CreateUnbounded<CartFleetItemResponse>();
        var cashierUpdates = Channel.CreateUnbounded<CashierQueueItemResponse>();

        await using var staffHub = CreateHub(_factory.CreateToken(UserRoles.Staff, subject: _staffId.ToString()));
        staffHub.On<CartFleetItemResponse>("CartUpdated", item => cartUpdates.Writer.TryWrite(item));
        staffHub.On<CashierQueueItemResponse>("CashierPaymentUpdated", item => cashierUpdates.Writer.TryWrite(item));
        await staffHub.StartAsync();
        await staffHub.InvokeAsync("JoinSessionsGroup");
        await staffHub.InvokeAsync("JoinCashierQueueGroup");

        await using var cartHub = CreateHub();
        await cartHub.StartAsync();
        await cartHub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", CartId, CartToken);

        // 1. Open session, add item, initiate CASH payment -> cashier sees Pending, then staff closes session -> cashier sees Cancelled!
        var session1 = await cartHub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());
        await AddOneItemAsync(cartHub, session1.SessionId, sequence: 1);

        var cashInit = await cartHub.InvokeAsync<PaymentInitiationResponse>(
            "InitiatePayment", session1.SessionId, new InitiatePaymentRequest("cash", IdempotencyKey: "close-cancel-test"));
        Assert.Equal(PaymentStatus.Pending, cashInit.Payment.Status);
        var pendingPush = await ReadWithTimeoutAsync(cashierUpdates.Reader);
        Assert.Equal(PaymentStatus.Pending, pendingPush.Status);

        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken(UserRoles.Staff, subject: _staffId.ToString()));
        var closeResp = await _client.PostAsJsonAsync($"/api/v1/sessions/{session1.SessionId}/close", new CloseSessionRequest(_staffId, CloseReason.StaffClosed));
        Assert.Equal(HttpStatusCode.OK, closeResp.StatusCode);

        var cancelledPush = await ReadWithTimeoutAsync(cashierUpdates.Reader);
        Assert.Equal(cashInit.Payment.Id, cancelledPush.PaymentId);
        Assert.Equal(PaymentStatus.Cancelled, cancelledPush.Status);

        // Drain any prior CartUpdated messages before testing instant payment broadcast
        while (cartUpdates.Reader.TryRead(out _)) { }

        // 2. Open second session, add item, pay with mock_instant -> CartUpdated MUST broadcast HasActiveSession == false
        var session2 = await cartHub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());
        await AddOneItemAsync(cartHub, session2.SessionId, sequence: 1);
        while (cartUpdates.Reader.TryRead(out _)) { }

        var instant = await cartHub.InvokeAsync<PaymentInitiationResponse>(
            "InitiatePayment", session2.SessionId, new InitiatePaymentRequest("mock_instant", IdempotencyKey: "instant-cart-update"));
        Assert.Equal(PaymentStatus.Succeeded, instant.Payment.Status);

        var afterInstant = await ReadWithTimeoutAsync(cartUpdates.Reader);
        Assert.Equal(CartId, afterInstant.CartId);
        Assert.False(afterInstant.HasActiveSession);
    }

    private HubConnection CreateHub(string? bearerToken = null) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(_factory.Server.BaseAddress, "/hubs/cart"), options =>
            {
                options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
                if (!string.IsNullOrWhiteSpace(bearerToken))
                    options.AccessTokenProvider = () => Task.FromResult<string?>(bearerToken);
            })
            .Build();

    private static async Task AddOneItemAsync(HubConnection hub, Guid sessionId, int sequence)
    {
        var now = DateTime.UtcNow;
        var req = new CartMovementRequest(
            EventId: Guid.NewGuid(),
            MovementId: Guid.NewGuid(),
            Sequence: sequence,
            DeviceBootId: Guid.NewGuid(),
            StartedAtUtc: now.AddSeconds(-2),
            EndedAtUtc: now,
            Items: [new CartMovementItemRequest(CartItemAction.Enter, Barcode, CartItemSource.Vision, Confidence: 0.98f)],
            Weight: new BasketWeightDto(0, 180, IsStable: true));
        var result = await hub.InvokeAsync<CartMovementResult>("ReportCartMovement", sessionId, req);
        Assert.Equal("Accepted", result.Movement.Status);
    }

    private static async Task<T> ReadWithTimeoutAsync<T>(ChannelReader<T> reader)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await reader.ReadAsync(cts.Token);
    }
}
