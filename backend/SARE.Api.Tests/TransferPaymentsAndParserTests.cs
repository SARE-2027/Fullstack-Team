using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using SARE.Application.Common.Security;
using SARE.Application.DTOs.Cart;
using SARE.Application.DTOs.Payments;
using SARE.Domain.Catalog;
using SARE.Domain.Enums;
using SARE.Domain.Users;
using SARE.Infrastructure.Payments;
using SARE.Infrastructure.Persistence;

namespace SARE.Api.Tests;

public sealed class TransferPaymentsAndParserTests : IAsyncLifetime
{
    private const string Cart1 = "VF-CART-01";
    private const string Cart2 = "VF-CART-02";
    private const string Token = "vf-cart-secret";
    private const string BarcodeWhole = "6223000222222";
    private const string BarcodeFractional = "6223000333333";

    private readonly CatalogApiFactory _factory = new();
    private HttpClient _client = null!;
    private Guid _staffId;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient();
        _staffId = Guid.NewGuid();

        await _factory.InDatabaseAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            await DbInitializer.SeedDefaultPaymentMethodsAsync(db);

            db.Users.Add(new User { Id = _staffId, Name = "Staff", Email = "staff@sare.test", UserName = "staff@sare.test", IsActive = true });
            db.Carts.AddRange(
                new Domain.Cart.Cart { Id = Cart1, TokenHash = TokenHasher.HashToken(Token), BatteryPct = 90 },
                new Domain.Cart.Cart { Id = Cart2, TokenHash = TokenHasher.HashToken(Token), BatteryPct = 90 });

            var category = new Category { Id = Guid.NewGuid(), NameAr = "مشروبات", NameEn = "Drinks" };
            var product = new Product { Id = Guid.NewGuid(), CategoryId = category.Id, NameAr = "عصير", NameEn = "Juice" };
            db.Categories.Add(category);
            db.Products.Add(product);
            db.ProductVariants.AddRange(
                new ProductVariant { Id = Guid.NewGuid(), ProductId = product.Id, Barcode = BarcodeWhole, PriceMinor = 6500, WeightG = 250, IsActive = true },
                new ProductVariant { Id = Guid.NewGuid(), ProductId = product.Id, Barcode = BarcodeFractional, PriceMinor = 6550, WeightG = 250, IsActive = true });
            await db.SaveChangesAsync();
        });
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public void ParserHandlesArabicEnglishDigitsAndRejectsOutgoingTransfers()
    {
        var parser = new TransferNotificationParser();

        var vfAr = parser.Parse("vodafone_cash", "تم استلام مبلغ ١٢٥٫٥٠ جنيه من رقم ٠١٠١٢٣٤٥٦٧٨ رصيدك الحالي ٥٠٠ جنيه");
        Assert.True(vfAr.Parsed);
        Assert.Equal(12550, vfAr.AmountMinor);
        Assert.Equal("01012345678", vfAr.SenderIdentifier);

        var vfEn = parser.Parse("vodafone_cash", "You received EGP 65.00 from +201098765432 on your Vodafone Cash wallet.");
        Assert.True(vfEn.Parsed);
        Assert.Equal(6500, vfEn.AmountMinor);
        Assert.Equal("01098765432", vfEn.SenderIdentifier);

        var insta = parser.Parse("instapay", "InstaPay: You received 250 EGP from kareem@instapay. Remarks: SARE-AB12CD");
        Assert.True(insta.Parsed);
        Assert.Equal(25000, insta.AmountMinor);
        Assert.Equal("kareem@instapay", insta.SenderIdentifier);
        Assert.Equal("SARE-AB12CD", insta.ReferenceCode);

        // Outgoing transfers must NEVER be accepted as incoming payments
        var outgoingAr = parser.Parse("vodafone_cash", "تم تحويل مبلغ 65 جنيه إلى رقم 01012345678 بنجاح");
        Assert.False(outgoingAr.Parsed);

        var outgoingEn = parser.Parse("instapay", "You sent EGP 65.00 to ahmed@instapay");
        Assert.False(outgoingEn.Parsed);
    }

    [Fact]
    public async Task VodafoneCashGeneratesUssdQrAcceptsProofAndAutoMatchesViaSmsInbox()
    {
        await using var cartHub = CreateHub();
        await cartHub.StartAsync();
        await cartHub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", Cart1, Token);
        var session = await cartHub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());
        await AddItemAsync(cartHub, session.SessionId, BarcodeWhole, 1);

        // Initiate Vodafone Cash for whole 65 EGP -> generates USSD *9*7*...*65#
        var initiated = await cartHub.InvokeAsync<PaymentInitiationResponse>(
            "InitiatePayment", session.SessionId, new InitiatePaymentRequest("vodafone_cash"));
        Assert.Equal(PaymentStatus.Pending, initiated.Payment.Status);
        Assert.Equal(PaymentActionType.TransferInstructions, initiated.Payment.ActionType);
        Assert.NotNull(initiated.Payment.Metadata);
        Assert.Equal("*9*7*01000000000*65#", initiated.Payment.Metadata!.Value.GetProperty("ussdCode").GetString());

        // Customer submits proof with +20 format phone
        var proofed = await cartHub.InvokeAsync<PaymentTransactionResponse>(
            "SubmitTransferProof", session.SessionId, initiated.Payment.Id,
            new SubmitTransferProofRequest("+201055554444", "TX-9981"));
        Assert.NotNull(proofed.CustomerSubmittedAtUtc);
        Assert.Equal("+201055554444", proofed.SenderIdentifier);

        // Wrong secret -> 401
        using var badSecretReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/payments/webhooks/transfer-inbox")
        {
            Content = JsonContent.Create(new TransferInboxRequest("vodafone_cash", "تم استلام مبلغ 65 جنيه من رقم 01055554444"))
        };
        badSecretReq.Headers.Add("X-Transfer-Secret", "wrong-secret");
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.SendAsync(badSecretReq)).StatusCode);

        // Correct secret with normalized 01055554444 -> auto-matches & closes session
        var result = await SendTransferInboxAsync("vodafone_cash", "تم استلام مبلغ 65.00 جنيه من رقم 01055554444", "vf-sms-1");
        Assert.Equal("matched_settled", result.Outcome);
        Assert.Equal(initiated.Payment.Id, result.MatchedPaymentId);

        // Duplicate SMS event is idempotent
        var duplicate = await SendTransferInboxAsync("vodafone_cash", "تم استلام مبلغ 65.00 جنيه من رقم 01055554444", "vf-sms-1");
        Assert.StartsWith("duplicate:", duplicate.Outcome);

        // Verify session closed as paid
        var after = await cartHub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", Cart1, Token);
        Assert.Null(after); // No open session remaining

        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken(UserRoles.Admin));
        var closedSession = await _client.GetFromJsonAsync<CartSummaryResponse>($"/api/v1/admin/sessions/{session.SessionId}");
        Assert.Equal("closed", closedSession!.Status);
        Assert.Equal("paid", closedSession.CloseReason);
    }

    [Fact]
    public async Task FractionalVodafoneCashOmitsUssdShortcutCleanly()
    {
        await using var cartHub = CreateHub();
        await cartHub.StartAsync();
        await cartHub.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", Cart1, Token);
        var session = await cartHub.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());
        await AddItemAsync(cartHub, session.SessionId, BarcodeFractional, 1);

        var initiated = await cartHub.InvokeAsync<PaymentInitiationResponse>(
            "InitiatePayment", session.SessionId, new InitiatePaymentRequest("vodafone_cash"));
        Assert.Equal(6550, initiated.Payment.AmountMinor);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, initiated.Payment.Metadata!.Value.GetProperty("ussdCode").ValueKind);
        Assert.Equal("01000000000", initiated.Payment.ActionPayload);
    }

    [Fact]
    public async Task AmbiguousSameAmountTransfersNeverAutoApproveWrongCartAndAlertCashier()
    {
        var alerts = Channel.CreateUnbounded<TransferInboxAlertDto>();
        await using var staffHub = CreateHub(_factory.CreateToken(UserRoles.Staff, subject: _staffId.ToString()));
        staffHub.On<TransferInboxAlertDto>("TransferNotificationReceived", a => alerts.Writer.TryWrite(a));
        await staffHub.StartAsync();
        await staffHub.InvokeAsync("JoinCashierQueueGroup");

        await using var hub1 = CreateHub();
        await using var hub2 = CreateHub();
        await hub1.StartAsync();
        await hub2.StartAsync();

        await hub1.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", Cart1, Token);
        var s1 = await hub1.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());
        await AddItemAsync(hub1, s1.SessionId, BarcodeWhole, 1);
        var p1 = await hub1.InvokeAsync<PaymentInitiationResponse>("InitiatePayment", s1.SessionId, new InitiatePaymentRequest("vodafone_cash"));

        await hub2.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", Cart2, Token);
        var s2 = await hub2.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest());
        await AddItemAsync(hub2, s2.SessionId, BarcodeWhole, 1);
        var p2 = await hub2.InvokeAsync<PaymentInitiationResponse>("InitiatePayment", s2.SessionId, new InitiatePaymentRequest("vodafone_cash"));

        // Incoming SMS with NO matching sender proof or reference code -> AMBIGUOUS!
        var inbox = await SendTransferInboxAsync("vodafone_cash", "تم استلام مبلغ 65 جنيه من رقم 01077778888", "vf-ambig-1");
        Assert.Equal("ambiguous_match", inbox.Outcome);
        Assert.Null(inbox.MatchedPaymentId);

        // Staff receives real-time alert listing both candidate payment IDs
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var alert = await alerts.Reader.ReadAsync(cts.Token);
        Assert.Equal("ambiguous_match", alert.Outcome);
        Assert.Contains(p1.Payment.Id, alert.CandidatePaymentIds);
        Assert.Contains(p2.Payment.Id, alert.CandidatePaymentIds);

        // Neither session was closed prematurely
        Assert.NotNull(await hub1.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", Cart1, Token));
        Assert.NotNull(await hub2.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", Cart2, Token));
    }

    private async Task<TransferInboxResult> SendTransferInboxAsync(string provider, string message, string eventId)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/payments/webhooks/transfer-inbox")
        {
            Content = JsonContent.Create(new TransferInboxRequest(provider, message, eventId))
        };
        req.Headers.Add("X-Transfer-Secret", _factory.TransferInboxSecret);
        var resp = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return (await resp.Content.ReadFromJsonAsync<TransferInboxResult>())!;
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

    private static async Task AddItemAsync(HubConnection hub, Guid sessionId, string barcode, int seq)
    {
        var now = DateTime.UtcNow;
        var req = new CartMovementRequest(
            Guid.NewGuid(), Guid.NewGuid(), seq, Guid.NewGuid(), now.AddSeconds(-2), now,
            [new CartMovementItemRequest(CartItemAction.Enter, barcode, CartItemSource.Vision, 0.99f)],
            new BasketWeightDto(0, 250, true));
        await hub.InvokeAsync<CartMovementResult>("ReportCartMovement", sessionId, req);
    }
}
