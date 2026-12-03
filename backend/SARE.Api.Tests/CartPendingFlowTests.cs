using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using System.Net.Http.Json;
using SARE.Application.Common.Security;
using SARE.Application.DTOs.Cart;
using SARE.Application.Services;
using SARE.Domain.Cart;
using SARE.Domain.Catalog;
using SARE.Domain.Enums;

namespace SARE.Api.Tests;

// السيناريوهات المتفق عليها تُختبر من Hub حقيقي مع الحفظ والرد الكامل للسيشن.
public sealed class CartPendingFlowTests : IAsyncLifetime
{
    private const string CartId = "PENDING-CART";
    private const string Token = "pending-cart-token";
    private readonly CatalogApiFactory _factory = new();
    private readonly Guid _boot = Guid.NewGuid();
    private HubConnection _cart = null!;
    private Guid _session;

    public async Task InitializeAsync()
    {
        _factory.CreateClient();
        await _factory.InDatabaseAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            db.Carts.Add(new Cart { Id = CartId, TokenHash = TokenHasher.HashToken(Token) });
            var category = new Category { Id = Guid.NewGuid(), NameAr = "تصنيف", NameEn = "Category" };
            var product = new Product { Id = Guid.NewGuid(), CategoryId = category.Id, NameAr = "منتج", NameEn = "Product", WeightTolerancePercent = 0m };
            db.Categories.Add(category);
            db.Products.Add(product);
            foreach (var (barcode, weight, price) in new[]
            {
                ("A", 100, 1000), ("B", 200, 2000), ("C", 300, 3000), ("D", 100, 1500), ("E", 60, 600), ("MILK", 1000, 5000)
            })
                db.ProductVariants.Add(new ProductVariant
                { Id = Guid.NewGuid(), ProductId = product.Id, Barcode = barcode, WeightG = weight,
                    PriceMinor = price });
            await db.SaveChangesAsync();
        });
        _cart = await ConnectAsync();
        _session = (await _cart.InvokeAsync<CartSummaryResponse>("StartSession", new CartStartSessionRequest())).SessionId;
    }

    public async Task DisposeAsync()
    {
        await _cart.DisposeAsync();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task ScanAndTwoKnownEntriesLeaveOnlyTheWeakCandidateForResidualWeight()
    {
        var result = await ReportAsync([Scan("D"), Enter("A"), Enter("B"), Enter("C") with { Confidence = 0.5f }], new(0, 600, true));
        Assert.Equal(7500, result.Session.TotalMinor);
        Assert.Equal(600, result.Session.ExpectedBasketWeightG);
        Assert.Equal(0, result.Session.PendingWeightG);
        Assert.Equal(BasketPresence.Unconfirmed, result.Session.Items.Single(item => item.Barcode == "D").BasketPresence);
        var supported = result.Movement.Items.Single(item => item.Barcode == "C");
        Assert.Equal("WEIGHT_SUPPORTED", supported.ReasonCode);
        Assert.Equal(0.5f, supported.Confidence);
        Assert.True(result.Session.CanCheckout);
    }

    [Fact]
    public async Task FailedWeakCandidateOnlyAddsItsActualResidualMassToPending()
    {
        var result = await ReportAsync([Scan("D"), Enter("A"), Enter("B"), Enter("C") with { Confidence = 0.5f }], new(0, 650, true));
        Assert.Equal(4500, result.Session.TotalMinor);
        Assert.Equal(350, result.Session.PendingWeightG);
        Assert.DoesNotContain(result.Session.Items, item => item.Barcode == "C");
        Assert.All(result.Movement.Items.Take(3), item => Assert.Equal("Accepted", item.Outcome));
        Assert.False(result.Session.CanCheckout);
    }

    [Theory]
    [InlineData(0.90f, true)]
    [InlineData(0.899f, false)]
    public async Task TheConfiguredConfidenceBoundaryIsInclusiveWithoutRoundingItBelowTheThreshold(
        float confidence, bool identified)
    {
        var result = await ReportAsync([Enter("A") with { Confidence = confidence }], new(0, 200, true));
        Assert.Equal(identified ? 1000 : 0, result.Session.TotalMinor);
        Assert.Equal(identified ? 100 : 200, result.Session.PendingWeightG);
        Assert.Equal(identified ? 1 : 0, result.Session.Items.Count);
    }

    [Theory]
    [InlineData("A", null)]
    [InlineData(null, 0.99f)]
    public async Task MissingBarcodeOrConfidenceCannotBeRescuedFromWeight(string? barcode, float? confidence)
    {
        var result = await ReportAsync([Enter(barcode) with { Confidence = confidence }], new(0, 100, true));
        Assert.Empty(result.Session.Items);
        Assert.Equal(100, result.Session.PendingWeightG);
        Assert.Equal("Unknown", result.Movement.Items[0].Outcome);
    }

    [Fact]
    public async Task CombinedWeightDoesNotIdentifyTwoWeakCandidates()
    {
        var result = await ReportAsync([Enter("A") with { Confidence = 0.5f }, Enter("B") with { Confidence = 0.5f }], new(0, 300, true));
        Assert.Empty(result.Session.Items);
        Assert.Equal(300, result.Session.PendingWeightG);
    }

    [Fact]
    public async Task PiecesMissedCompletelyByTheCameraStillCreateUnexplainedMass()
    {
        var result = await ReportAsync([Enter("A")], new(0, 300, true));
        Assert.Equal("A", Assert.Single(result.Session.Items).Barcode);
        Assert.Equal(200, result.Session.PendingWeightG);
        Assert.Single(result.Movement.Items);
    }

    [Fact]
    public async Task UnknownMassAccumulatesWhileKnownEntriesAndScansContinue()
    {
        await ReportAsync([Enter(null)], new(0, 200, true));
        await ReportAsync([Enter("B")], new(200, 400, true));
        await ReportAsync([Enter(null), Enter(null)], new(400, 700, true));
        var result = await ReportAsync([Scan("A")]);
        Assert.Equal(500, result.Session.PendingWeightG);
        Assert.Equal(3000, result.Session.TotalMinor);
        Assert.Equal(2, result.Session.Items.Count);
        Assert.Equal(BasketState.Pending, result.Session.BasketState);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task MissingOrMergedUnknownObservationsDoNotChangePendingMassOrInterruptKnownItemsAndScanPlacement(
        int unknownObservations)
    {
        var observations = new List<CartMovementItemRequest> { Scan("D"), Enter("A") };
        observations.AddRange(Enumerable.Range(0, unknownObservations).Select(_ => Enter(null)));
        var result = await ReportAsync(observations, new(0, 300, true));
        Assert.Equal(200, result.Session.PendingWeightG);
        Assert.Equal(2500, result.Session.TotalMinor);
        Assert.Equal(2, result.Session.Items.Count);
        Assert.Equal(BasketPresence.Unconfirmed, result.Session.Items.Single(item => item.Barcode == "D").BasketPresence);
        var heldId = result.Session.Items.Single(item => item.Barcode == "D").Id;

        var knownEntry = await ReportAsync([Enter("B")], new(300, 500, true));
        Assert.Equal(200, knownEntry.Session.PendingWeightG);
        var placed = await ReportAsync([Enter("D")], new(500, 600, true));
        Assert.Equal(4500, placed.Session.TotalMinor);
        Assert.Equal(200, placed.Session.PendingWeightG);
        Assert.Equal(BasketPresence.Inside, placed.Session.Items.Single(item => item.Id == heldId).BasketPresence);
        Assert.Equal(3, placed.Session.Items.Count);
        Assert.Equal(BasketState.Pending, placed.Session.BasketState);
    }

    [Fact]
    public async Task ReturningUnknownContentsThenScanningIsAnOrdinaryNewPurchase()
    {
        await ReportAsync([Enter(null)], new(0, 200, true));
        var returned = await ReportAsync([Exit(null)], new(200, 0, true));
        Assert.Equal(0, returned.Session.PendingWeightG);
        Assert.True(returned.Session.CanCheckout);
        var scan = await ReportAsync([Scan("A")]);
        var result = await ReportAsync([Enter("A")], new(0, 100, true));
        Assert.Equal(scan.Session.Items[0].Id, Assert.Single(result.Session.Items).Id);
        Assert.Equal(1000, result.Session.TotalMinor);
        await Assert.ThrowsAsync<HubException>(() => _cart.InvokeAsync("ClarifyCartItems", _session, new { }));
    }

    [Fact]
    public async Task NormalScanDoesNotConsumePendingAndPlacementDoesNotChargeTwice()
    {
        await ReportAsync([Enter(null)], new(0, 100, true));
        var scan = await ReportAsync([Scan("A")]);
        Assert.Equal(100, scan.Session.PendingWeightG);
        Assert.Equal(1000, scan.Session.TotalMinor);
        Assert.Equal(BasketPresence.Unconfirmed, Assert.Single(scan.Session.Items).BasketPresence);
        var placed = await ReportAsync([Enter("A")], new(100, 200, true));
        Assert.Equal(1000, placed.Session.TotalMinor);
        Assert.Equal(100, placed.Session.PendingWeightG);
        Assert.Equal(scan.Session.Items[0].Id, Assert.Single(placed.Session.Items).Id);
    }

    [Fact]
    public async Task VisibleExitWithoutPendingRemovesTheKnownPurchase()
    {
        await ReportAsync([Enter("A")], new(0, 100, true));
        var result = await ReportAsync([Exit("A")], new(100, 0, true));
        Assert.Empty(result.Session.Items);
        Assert.True(result.Session.CanCheckout);
    }

    [Fact]
    public async Task BlindExitWithOneCompleteFinancialCombinationIsAppliedAutomatically()
    {
        await ReportAsync([Enter("A")], new(0, 100, true));
        var result = await ReportAsync([Exit(null)], new(100, 0, true));
        Assert.Empty(result.Session.Items);
        Assert.Equal("UNIQUE_WEIGHT_MATCH", result.Movement.ReasonCode);
        Assert.True(result.Session.CanCheckout);
    }

    [Fact]
    public async Task EmptyInvoiceSelectionIsNotAWeightMatchForABlindExitWithoutPending()
    {
        await ReportAsync([Enter("A")], new(0, 100, true));
        var result = await ReportAsync([Exit(null)], new(100, 95, true));
        Assert.Equal(1000, result.Session.TotalMinor);
        Assert.Equal("NO_EXIT_MATCH", result.Movement.ReasonCode);
        Assert.Equal(BasketState.NeedsStaff, result.Session.BasketState);
        Assert.False(result.Session.CanCheckout);
    }

    [Fact]
    public async Task BlindExitWithCompetingInvoiceCombinationsRequiresAChoice()
    {
        var original = await ReportAsync([Enter("A"), Enter("D")], new(0, 200, true));
        var exit = await ReportAsync([Exit(null)], new(200, 100, true));
        Assert.Equal(2500, exit.Session.TotalMinor);
        Assert.Equal(2, exit.Session.ExitChoices.Count);
        var choice = await ChoiceAsync(exit.Movement.MovementId, [original.Session.Items.Single(item => item.Barcode == "A").Id]);
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session, choice);
        var replay = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session, choice);
        Assert.Equal(1500, result.Session.TotalMinor);
        Assert.Equal("D", Assert.Single(result.Session.Items).Barcode);
        Assert.Equal(result.Session.Version, replay.Session.Version);
        Assert.True(result.Session.CanCheckout);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AVisibleInvoiceBarcodeDuringPendingAsksWhichPhysicalUnitLeft(bool invoiceUnitLeft)
    {
        var original = await ReportAsync([Enter("A")], new(0, 100, true));
        await ReportAsync([Enter(null)], new(100, 200, true));
        var exit = await ReportAsync([Exit("A")], new(200, 100, true));
        Assert.Equal(1000, exit.Session.TotalMinor);
        Assert.Equal(100, exit.Session.PendingWeightG);
        Assert.Equal(100, exit.Movement.UnconfirmedExitWeightG);
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(exit.Movement.MovementId, invoiceUnitLeft ? [original.Session.Items[0].Id] : []));
        Assert.Equal(invoiceUnitLeft ? 0 : 1000, result.Session.TotalMinor);
        Assert.Equal(invoiceUnitLeft ? 100 : 0, result.Session.PendingWeightG);
        Assert.Equal(!invoiceUnitLeft, result.Session.CanCheckout);
    }

    [Fact]
    public async Task KnownExitLargerThanPendingRemovesItsInvoiceUnitWithoutOfferingEqualWeightAlternatives()
    {
        var original = await ReportAsync([Enter("A"), Enter("B"), Enter("C")], new(0, 600, true));
        await ReportAsync([Enter(null)], new(600, 700, true));
        var request = await RequestAsync([Exit("C")], new(700, 400, true));
        var result = await SendAsync(request);
        Assert.Equal(3000, result.Session.TotalMinor);
        Assert.Equal(100, result.Session.PendingWeightG);
        Assert.DoesNotContain(result.Session.Items, item => item.Barcode == "C");
        Assert.Contains(result.Session.Items, item => item.Id == original.Session.Items.Single(unit => unit.Barcode == "A").Id);
        Assert.Contains(result.Session.Items, item => item.Id == original.Session.Items.Single(unit => unit.Barcode == "B").Id);
        Assert.Empty(result.Session.ExitChoices);
        Assert.Null(result.Session.CurrentExitMovementId);
        var retry = await SendAsync(request);
        Assert.Equal(result.Session.TotalMinor, retry.Session.TotalMinor);
        Assert.Equal(result.Session.Version, retry.Session.Version);
    }

    [Fact]
    public async Task KnownExitLargerThanPendingUsesTheOldestPurchaseWhenItsSkuHasDifferentPrices()
    {
        var original = await ReportAsync([Enter("B")], new(0, 200, true));
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "B")).PriceMinor = 3000;
            await db.SaveChangesAsync();
        });
        var newer = await ReportAsync([Enter("B")], new(200, 400, true));
        await ReportAsync([Enter(null)], new(400, 450, true));
        var result = await ReportAsync([Exit("B")], new(450, 250, true));
        Assert.Equal(3000, result.Session.TotalMinor);
        Assert.DoesNotContain(result.Session.Items, item => item.Id == original.Session.Items[0].Id);
        Assert.Equal(newer.Session.Items.Single(item => item.UnitPriceMinor == 3000).Id, Assert.Single(result.Session.Items).Id);
        Assert.Equal(50, result.Session.PendingWeightG);
        Assert.Null(result.Session.CurrentExitMovementId);
    }

    [Fact]
    public async Task KnownExitWithinPendingOffersOnlyItsMatchingInvoiceUnitOrPending()
    {
        var original = await ReportAsync([Enter("A"), Enter("D"), Enter("E")], new(0, 260, true));
        await ReportAsync([Enter(null)], new(260, 460, true));
        var result = await ReportAsync([Exit("A")], new(460, 360, true));
        var a = original.Session.Items.Single(item => item.Barcode == "A").Id;
        Assert.Equal(2, result.Session.ExitChoices.Count);
        Assert.Contains(result.Session.ExitChoices, choice => choice.SessionItemIds.Count == 0 && choice.PendingWeightG == 100);
        Assert.Contains(result.Session.ExitChoices, choice => choice.SessionItemIds.SequenceEqual(new[] { a }) && choice.PendingWeightG == 0);
        var rejoined = await SnapshotAsync();
        Assert.All(rejoined.ExitChoices, choice => Assert.All(choice.SessionItemIds, id => Assert.Equal(a, id)));
        Assert.Equal(result.Movement.MovementId, rejoined.CurrentExitMovementId);
    }

    [Theory]
    [InlineData("D")]
    [InlineData("E")]
    public async Task CustomerCannotReplaceAKnownPendingExitWithAnUnrelatedWeightCompatibleItem(string barcode)
    {
        var original = await ReportAsync([Enter("A"), Enter("D"), Enter("E")], new(0, 260, true));
        await ReportAsync([Enter(null)], new(260, 460, true));
        var exit = await ReportAsync([Exit("A")], new(460, 360, true));
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(exit.Movement.MovementId, [original.Session.Items.Single(item => item.Barcode == barcode).Id]));
        Assert.Equal(BasketState.NeedsStaff, result.Session.BasketState);
        Assert.Equal(3100, result.Session.TotalMinor);
        Assert.Equal(200, result.Session.PendingWeightG);
        Assert.False(result.Movement.ConfirmedByCustomer);
    }

    [Fact]
    public async Task PendingUncertaintyStillRequiresAChoiceWhenItCanCoverTheKnownExit()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.Products.SingleAsync()).WeightTolerancePercent = 10m;
            await db.SaveChangesAsync();
        });
        await ReportAsync([Enter("A"), Enter(null)], new(0, 190, true));
        var result = await ReportAsync([Exit("A")], new(190, 90, true));
        Assert.Equal(90, result.Session.PendingWeightG);
        Assert.Equal(10, result.Session.PendingWeightUncertaintyG);
        Assert.Equal(1000, result.Session.TotalMinor);
        Assert.Equal(2, result.Session.ExitChoices.Count);
        Assert.NotNull(result.Session.CurrentExitMovementId);
    }

    [Fact]
    public async Task MatchingKnownExitDoesNotConsumePendingForPackageVariationInsideTolerance()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.Products.SingleAsync()).WeightTolerancePercent = 3m;
            await db.SaveChangesAsync();
        });
        await ReportAsync([Enter("C")], new(0, 309, true));
        await ReportAsync([Enter(null)], new(309, 409, true));
        var result = await ReportAsync([Exit("C")], new(409, 100, true));
        Assert.Equal(0, result.Session.TotalMinor);
        Assert.Equal(100, result.Session.PendingWeightG);
        Assert.Null(result.Session.CurrentExitMovementId);
    }

    [Fact]
    public async Task PartiallyRemovingUncertainPendingDoesNotHideUnknownMassStillOnTheScale()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.Products.SingleAsync()).WeightTolerancePercent = 3m;
            await db.SaveChangesAsync();
        });
        var entered = await ReportAsync([Enter("C"), Enter(null)], new(0, 301, true));
        Assert.Equal(1, entered.Session.PendingWeightG);
        Assert.Equal(9, entered.Session.PendingWeightUncertaintyG);
        await ReportAsync([Exit("C")], new(301, 10, true));
        var partial = await ReportAsync([Exit(null)], new(10, 5, true));
        Assert.Equal(0, partial.Session.TotalMinor);
        Assert.Empty(partial.Session.Items);
        Assert.Equal(5, partial.Session.PendingWeightG);
        Assert.Equal(BasketState.Pending, partial.Session.BasketState);
        Assert.False(partial.Session.CanCheckout);
        var empty = await ReportAsync([Exit(null)], new(5, 0, true));
        Assert.Equal(0, empty.Session.PendingWeightG);
        Assert.True(empty.Session.CanCheckout);
    }

    [Fact]
    public async Task MultipleKnownExitsCanStillMixInvoiceAndPendingEvenWhenTheirTotalExceedsPending()
    {
        var original = await ReportAsync([Enter("A"), Enter("C")], new(0, 400, true));
        await ReportAsync([Enter(null)], new(400, 550, true));
        var result = await ReportAsync([Exit("A"), Exit("C")], new(550, 150, true));
        Assert.Equal(4000, result.Session.TotalMinor);
        Assert.Equal(2, result.Session.ExitChoices.Count);
        var c = original.Session.Items.Single(item => item.Barcode == "C").Id;
        Assert.Contains(result.Session.ExitChoices, choice => choice.SessionItemIds.SequenceEqual(new[] { c }) && choice.PendingWeightG == 100);
        var confirmed = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(result.Movement.MovementId, [c]));
        Assert.Equal("A", Assert.Single(confirmed.Session.Items).Barcode);
        Assert.Equal(1000, confirmed.Session.TotalMinor);
        Assert.Equal(50, confirmed.Session.PendingWeightG);
    }

    [Fact]
    public async Task KnownExitLargerThanPendingStillWaitsForTheOlderQuestionBeforeDeducting()
    {
        var original = await ReportAsync([Enter("A"), Enter("D"), Enter("C")], new(0, 500, true));
        await ReportAsync([Enter(null)], new(500, 550, true));
        var first = await ReportAsync([Exit(null)], new(550, 450, true));
        var later = await ReportAsync([Exit("C")], new(450, 150, true));
        Assert.Equal(first.Movement.MovementId, later.Session.CurrentExitMovementId);
        Assert.Equal(5500, later.Session.TotalMinor);
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(first.Movement.MovementId, [original.Session.Items.Single(item => item.Barcode == "A").Id]));
        Assert.Equal("D", Assert.Single(result.Session.Items).Barcode);
        Assert.Equal(1500, result.Session.TotalMinor);
        Assert.Equal(50, result.Session.PendingWeightG);
        Assert.Null(result.Session.CurrentExitMovementId);
    }

    [Fact]
    public async Task AnEarlierChoiceCannotConsumeAKnownLaterExitThatExceedsItsRemainingPending()
    {
        var original = await ReportAsync([Enter("A"), Enter("B"), Enter("C")], new(0, 600, true));
        await ReportAsync([Enter(null)], new(600, 650, true));
        var first = await ReportAsync([Exit(null)], new(650, 350, true));
        var later = await ReportAsync([Exit("C")], new(350, 50, true));
        Assert.Equal(first.Movement.MovementId, later.Session.CurrentExitMovementId);
        var c = original.Session.Items.Single(item => item.Barcode == "C").Id;
        Assert.DoesNotContain(later.Session.ExitChoices, choice => choice.SessionItemIds.Contains(c));
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(first.Movement.MovementId, original.Session.Items.Where(item => item.Barcode != "C").Select(item => item.Id).ToArray()));
        Assert.Equal(0, result.Session.TotalMinor);
        Assert.Equal(50, result.Session.PendingWeightG);
        Assert.Empty(result.Session.Items);
        Assert.Null(result.Session.CurrentExitMovementId);
    }

    [Fact]
    public async Task RecognizedNonInvoiceExitConsumesPendingEvenWithOtherEqualWeightProducts()
    {
        await ReportAsync([Enter("D")], new(0, 100, true));
        await ReportAsync([Enter(null)], new(100, 230, true));
        var result = await ReportAsync([Exit("A")], new(230, 100, true));
        Assert.Equal(0, result.Session.PendingWeightG);
        Assert.Equal(1500, result.Session.TotalMinor);
        Assert.Equal("D", Assert.Single(result.Session.Items).Barcode);
        Assert.True(result.Session.CanCheckout);
    }

    [Fact]
    public async Task BlindExitBelowPendingWithoutInvoiceCandidatesOnlyConsumesPending()
    {
        await ReportAsync([Enter("MILK")], new(0, 1000, true));
        await ReportAsync([Enter(null)], new(1000, 1200, true));
        var result = await ReportAsync([Exit(null)], new(1200, 1100, true));
        Assert.Equal(100, result.Session.PendingWeightG);
        Assert.Equal(5000, result.Session.TotalMinor);
        Assert.Null(result.Movement.UnconfirmedExitWeightG);
    }

    [Fact]
    public async Task PartialInvoicePlusPartialPendingIsARealChoiceEvenWithoutAWholeWeightInvoiceMatch()
    {
        var original = await ReportAsync([Enter("E")], new(0, 60, true));
        await ReportAsync([Enter(null)], new(60, 260, true));
        var exit = await ReportAsync([Exit(null)], new(260, 160, true));
        Assert.Equal(200, exit.Session.PendingWeightG);
        Assert.Contains(exit.Session.ExitChoices, choice => choice.InvoiceWeightG == 60 && choice.PendingWeightG == 40);
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(exit.Movement.MovementId, [original.Session.Items[0].Id]));
        Assert.Empty(result.Session.Items);
        Assert.Equal(160, result.Session.PendingWeightG);
    }

    [Fact]
    public async Task MilkAndOnlyPartOfUnknownContentsCanLeaveTogether()
    {
        var original = await ReportAsync([Enter("MILK")], new(0, 1000, true));
        await ReportAsync([Enter(null)], new(1000, 1200, true));
        var exit = await ReportAsync([Exit(null)], new(1200, 100, true));
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(exit.Movement.MovementId, [original.Session.Items[0].Id]));
        Assert.Equal(0, result.Session.TotalMinor);
        Assert.Equal(100, result.Session.PendingWeightG);
        Assert.False(result.Session.CanCheckout);
    }

    [Fact]
    public async Task AnExitLargerThanPendingWithoutAnyPossibleInvoicePartNeedsStaff()
    {
        await ReportAsync([Enter("MILK")], new(0, 1000, true));
        await ReportAsync([Enter(null)], new(1000, 1200, true));
        var result = await ReportAsync([Exit(null)], new(1200, 900, true));
        Assert.Equal(BasketState.NeedsStaff, result.Session.BasketState);
        Assert.Equal(200, result.Session.PendingWeightG);
        Assert.Equal(5000, result.Session.TotalMinor);
    }

    [Fact]
    public async Task ContradictoryCustomerSelectionDoesNotChangeTheInvoice()
    {
        await ReportAsync([Enter("MILK")], new(0, 1000, true));
        await ReportAsync([Enter(null)], new(1000, 1100, true));
        var exit = await ReportAsync([Exit(null)], new(1100, 100, true));
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(exit.Movement.MovementId, []));
        Assert.Equal(BasketState.NeedsStaff, result.Session.BasketState);
        Assert.Equal(5000, result.Session.TotalMinor);
        Assert.Equal(100, result.Session.PendingWeightG);
    }

    [Fact]
    public async Task ScanCanContinueWhileAnExitQuestionWaitsForAnAnswer()
    {
        var original = await ReportAsync([Enter("A"), Enter("D")], new(0, 200, true));
        var exit = await ReportAsync([Exit(null)], new(200, 100, true));
        await ReportAsync([Scan("B")]);
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(exit.Movement.MovementId, [original.Session.Items.Single(item => item.Barcode == "A").Id]));
        Assert.Equal(3500, result.Session.TotalMinor);
        Assert.Equal(2, result.Session.Items.Count);
        Assert.True(result.Session.CanCheckout);
    }

    [Fact]
    public async Task OldVersionChoiceCannotBeAppliedAfterTheSessionChanges()
    {
        var original = await ReportAsync([Enter("A"), Enter("D")], new(0, 200, true));
        var exit = await ReportAsync([Exit(null)], new(200, 100, true));
        var choice = await ChoiceAsync(exit.Movement.MovementId, [original.Session.Items[0].Id]);
        await ReportAsync([Scan("B")]);
        await Assert.ThrowsAsync<HubException>(() => _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session, choice));
        Assert.Equal(4500, (await SnapshotAsync()).TotalMinor);
    }

    [Fact]
    public async Task AProblemInOneItemDoesNotSkipALaterRecognizedItem()
    {
        var result = await ReportAsync([Exit("A") with { SessionItemId = Guid.NewGuid() }, Enter("B"), Scan("D")], new(0, 200, true));
        Assert.Equal(3500, result.Session.TotalMinor);
        Assert.Equal("Accepted", result.Movement.Items[1].Outcome);
        Assert.Equal("Accepted", result.Movement.Items[2].Outcome);
        Assert.Equal(BasketState.NeedsStaff, result.Session.BasketState);
    }

    [Fact]
    public async Task SimultaneousUnknownDirectionsDoNotDiscardRecognizedItemsOrScans()
    {
        var result = await ReportAsync([Enter(null), Exit(null), Enter("B"), Scan("A")], new(0, 200, true));
        Assert.Equal(3000, result.Session.TotalMinor);
        Assert.Equal(2, result.Session.Items.Count);
        Assert.Equal(BasketState.NeedsStaff, result.Session.BasketState);
    }

    [Fact]
    public async Task AWaitingScanUsesItsOriginalSnapshotForWeakPlacement()
    {
        var scan = await ReportAsync([Scan("A")]);
        await _factory.InDatabaseAsync(async db =>
        {
            var variant = await db.ProductVariants.SingleAsync(item => item.Barcode == "A");
            variant.PriceMinor = 9999;
            variant.WeightG = 900;
            variant.IsActive = false;
            await db.SaveChangesAsync();
        });
        var result = await ReportAsync([Enter("A") with { Confidence = 0.5f }], new(0, 100, true));
        Assert.Equal(scan.Session.Items[0].Id, Assert.Single(result.Session.Items).Id);
        Assert.Equal(1000, result.Session.TotalMinor);
        Assert.Equal(100, result.Session.ExpectedBasketWeightG);
    }

    [Fact]
    public async Task AWaitingScanWithAMissingHistoricalWeightNeedsStaffInsteadOfInventingASnapshot()
    {
        var scan = await ReportAsync([Scan("A")]);
        await _factory.InDatabaseAsync(async db =>
        {
            var historical = await db.SessionItems.SingleAsync();
            historical.ExpectedWeightG = null;
            await db.SaveChangesAsync();
        });
        var result = await ReportAsync([Enter("A")], new(0, 100, true));
        Assert.Equal(scan.Session.Items[0].Id, Assert.Single(result.Session.Items).Id);
        Assert.Equal("WEIGHT_SNAPSHOT_MISSING", result.Movement.ReasonCode);
        Assert.Null(result.Session.Items[0].ExpectedWeightG);
        Assert.False(result.Session.CanCheckout);
    }

    [Fact]
    public async Task CustomerCanAskForStaffWithoutChangingTheInvoice()
    {
        await ReportAsync([Enter("A"), Enter("D")], new(0, 200, true));
        var exit = await ReportAsync([Exit(null)], new(200, 100, true));
        var request = (await ChoiceAsync(exit.Movement.MovementId, [])) with { NeedsStaff = true };
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session, request);
        Assert.Equal(2500, result.Session.TotalMinor);
        Assert.Equal(BasketState.NeedsStaff, result.Session.BasketState);
        Assert.Equal("CUSTOMER_REQUESTED_HELP", result.Movement.ReasonCode);
        Assert.False(result.Session.CanCheckout);
    }

    [Fact]
    public async Task SmallPendingDoesNotDisappearWhenKnownGoodsMove()
    {
        await ReportAsync([Enter(null)], new(0, 5, true));
        await ReportAsync([Enter("A")], new(5, 105, true));
        var knownRemoved = await ReportAsync([Exit("A")], new(105, 5, true));
        Assert.Equal(0, knownRemoved.Session.TotalMinor);
        Assert.Null(knownRemoved.Session.CurrentExitMovementId);
        Assert.Equal(5, knownRemoved.Session.PendingWeightG);
        Assert.False(knownRemoved.Session.CanCheckout);
        var returned = await ReportAsync([Exit(null)], new(5, 0, true));
        Assert.True(returned.Session.CanCheckout);
    }

    [Fact]
    public async Task TruncatedSearchCannotClaimThatTheSolutionIsUnique()
    {
        await ReportAsync(Enumerable.Range(0, 11).Select(_ => Enter("A")).ToArray(), new(0, 1100, true));
        var result = await ReportAsync([Exit(null)], new(1100, 0, true));
        Assert.Equal(11000, result.Session.TotalMinor);
        Assert.Equal("SELECT_EXIT_ITEMS", result.Movement.ReasonCode);
        Assert.False(result.Session.CanCheckout);
    }

    [Fact]
    public async Task ClosingAndCheckoutAreBlockedByUnexplainedMassOnTheServer()
    {
        var pending = await ReportAsync([Enter(null)], new(0, 100, true));
        await Assert.ThrowsAsync<HubException>(() => _cart.InvokeAsync<CartSummaryResponse>("CloseSession", _session));
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", _factory.CreateToken());
        var checkout = await client.PostAsync($"/api/v1/sessions/{_session}/checkout", null);
        Assert.False(checkout.IsSuccessStatusCode);
        Assert.False(pending.Session.CanCheckout);
    }

    [Fact]
    public async Task StaffRecountResolvesUnknownContentsWithoutReplayingTheirOldReports()
    {
        await ReportAsync([Enter("A")], new(0, 100, true));
        var unknown = await RequestAsync([Enter(null)], new(100, 300, true));
        await SendAsync(unknown);
        using var admin = _factory.CreateClient();
        admin.DefaultRequestHeaders.Authorization = new("Bearer", _factory.CreateToken());
        async Task<CartAuditCommand> CommandAsync(Guid? auditId = null)
        {
            var current = await SnapshotAsync();
            return new(Guid.NewGuid(), Guid.NewGuid(), current.LastMovementSequence + 1, _boot, current.Version) { AuditId = auditId };
        }
        async Task<CartMovementResult> AdminAsync(string action, Guid? auditId = null)
        {
            var response = await admin.PostAsJsonAsync($"/api/v1/sessions/{_session}/audit/{action}", await CommandAsync(auditId));
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<CartMovementResult>())!;
        }
        await _cart.InvokeAsync<CartMovementResult>("RequestStaff", _session, await CommandAsync());
        var audit = (await AdminAsync("start")).Session.Audit!.Id;
        await SendAsync((await RequestAsync([Scan("A")])) with { AuditId = audit });
        await SendAsync((await RequestAsync([], new(0, 100, true))) with { AuditId = audit });
        var restored = await AdminAsync("commit", audit);
        Assert.Equal(0, restored.Session.PendingWeightG);
        Assert.Equal(1000, restored.Session.TotalMinor);
        Assert.True(restored.Session.CanCheckout);
        var replay = await SendAsync(unknown);
        Assert.Equal("Cancelled", replay.Movement.Status);
        Assert.Equal(1000, replay.Session.TotalMinor);
    }

    [Theory]
    [InlineData("B", 200, 2000)]
    [InlineData("D", 100, 1500)]
    [InlineData("E", 60, 600)]
    public async Task KnownIngressDoesNotHideABlindExitBehindAPositiveZeroOrNegativeNetDelta(
        string barcode, int weight, int price)
    {
        await ReportAsync([Enter("A")], new(0, 100, true));
        // Even when the newly entered item ("D", 100g) has the same weight as the pre-existing item ("A", 100g),
        // the inferred blind exit must resolve strictly against pre-movement basket contents (< report.Sequence),
        // automatically removing "A" without offering "D" for swap fraud.
        var result = await ReportAsync([Enter(barcode)], new(100, weight, true));
        Assert.Equal(BasketState.Verified, result.Session.BasketState);
        Assert.Equal(barcode, Assert.Single(result.Session.Items).Barcode);
        Assert.Equal(price, result.Session.TotalMinor);
        Assert.Equal(0, result.Session.PendingWeightG);
        Assert.True(result.Session.CanCheckout);
    }

    [Fact]
    public async Task KnownAndUnknownEntriesContinueWhileOnlyTheOldestExitChoicesAreShown()
    {
        var initial = await ReportAsync([Enter("A"), Enter("D")], new(0, 200, true));
        var first = await ReportAsync([Exit(null)], new(200, 100, true));
        await ReportAsync([Enter("B")], new(100, 300, true));
        var addedUnknown = await ReportAsync([Enter(null)], new(300, 700, true));
        Assert.Equal(BasketState.Pending, addedUnknown.Session.BasketState);
        Assert.Equal(first.Movement.MovementId, addedUnknown.Session.CurrentExitMovementId);
        Assert.Equal(100, addedUnknown.Session.UnconfirmedExitWeightG);
        Assert.Equal(400, addedUnknown.Session.PendingWeightG);
        Assert.All(addedUnknown.Session.ExitChoices, choice => Assert.Equal(0, choice.PendingWeightG));
        await ReportAsync([Scan("E")]);
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(first.Movement.MovementId, [initial.Session.Items.Single(item => item.Barcode == "A").Id]));
        Assert.Equal(4100, result.Session.TotalMinor);
        Assert.Equal(400, result.Session.PendingWeightG);
        Assert.Null(result.Session.CurrentExitMovementId);
        Assert.False(result.Session.CanCheckout);
    }

    [Fact]
    public async Task TwoBlindExitsAreFifoAndTheRemainingUniqueExitSettlesAutomatically()
    {
        var initial = await ReportAsync([Enter("A"), Enter("D")], new(0, 200, true));
        var first = await ReportAsync([Exit(null)], new(200, 100, true));
        var second = await ReportAsync([Exit(null)], new(100, 0, true));
        Assert.Equal(2500, second.Session.TotalMinor);
        Assert.Equal(2, second.Session.ExitChoices.Count);
        Assert.Equal(200, second.Session.UnconfirmedExitWeightG);
        var laterAnswer = await ChoiceAsync(second.Movement.MovementId, [initial.Session.Items.Single(item => item.Barcode == "D").Id]);
        var error = await Assert.ThrowsAsync<HubException>(() => _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session, laterAnswer));
        Assert.Contains("EXIT_ORDER_REQUIRED", error.Message);
        Assert.Equal(second.Session.Version, (await SnapshotAsync()).Version);

        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", _factory.CreateToken());
        var http = await client.GetFromJsonAsync<CartSummaryResponse>($"/api/v1/sessions/{_session}");
        Assert.Equal(first.Movement.MovementId, http!.CurrentExitMovementId);
        Assert.Equal(200, http.UnconfirmedExitWeightG);

        var answer = await ChoiceAsync(first.Movement.MovementId, [initial.Session.Items.Single(item => item.Barcode == "A").Id]);
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session, answer);
        Assert.Empty(result.Session.Items);
        Assert.Empty(result.Session.PendingMovements);
        Assert.True(result.Session.CanCheckout);
        Assert.Equal(2, result.Movement.Items.Count(item => item.Effect == "Removed"));
        await _cart.InvokeAsync<CartSummaryResponse>("CloseSession", _session);
        var replay = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session, answer);
        Assert.Equal("closed", replay.Session.Status);
        Assert.Equal(0, replay.Session.TotalMinor);
    }

    [Fact]
    public async Task LaterUnknownMassCannotAnswerAnOlderExitQuestion()
    {
        await ReportAsync([Enter("A"), Enter("D")], new(0, 200, true));
        var first = await ReportAsync([Exit(null)], new(200, 100, true));
        await ReportAsync([Enter(null)], new(100, 200, true));
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(first.Movement.MovementId, []));
        Assert.Equal(BasketState.NeedsStaff, result.Session.BasketState);
        Assert.Equal(2500, result.Session.TotalMinor);
        Assert.Equal(100, result.Session.PendingWeightG);
    }

    [Fact]
    public async Task AWaitingScanPlacedLaterCannotBeSelectedForAnOlderExit()
    {
        var initial = await ReportAsync([Scan("A"), Scan("A"), Enter("A"), Enter("D")], new(0, 200, true));
        var first = await ReportAsync([Exit(null)], new(200, 100, true));
        var held = initial.Session.Items.Single(item => item.Barcode == "A" && item.BasketPresence == BasketPresence.Unconfirmed);
        var later = await ReportAsync([Enter("A")], new(100, 200, true));
        Assert.DoesNotContain(later.Session.ExitChoices, choice => choice.SessionItemIds.Contains(held.Id));
        var invalid = await ChoiceAsync(first.Movement.MovementId, [held.Id]);
        var error = await Assert.ThrowsAsync<HubException>(() => _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session, invalid));
        Assert.Contains("INVALID_ITEM_SELECTION", error.Message);
        var original = initial.Session.Items.Single(item => item.Barcode == "A" && item.BasketPresence == BasketPresence.Inside);
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(first.Movement.MovementId, [original.Id]));
        Assert.Contains(result.Session.Items, item => item.Id == held.Id);
        Assert.Equal(2500, result.Session.TotalMinor);
    }

    [Fact]
    public async Task ClearingOldPendingTurnsTheNextLargerBlindExitIntoANoPendingUniqueMatch()
    {
        await ReportAsync([Enter("A"), Enter("C")], new(0, 400, true));
        await ReportAsync([Enter(null)], new(400, 600, true));
        var first = await ReportAsync([Exit(null)], new(600, 400, true));
        var second = await ReportAsync([Exit(null)], new(400, 100, true));
        Assert.Equal(first.Movement.MovementId, second.Session.CurrentExitMovementId);
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(first.Movement.MovementId, []));
        Assert.Equal(0, result.Session.PendingWeightG);
        Assert.Equal("A", Assert.Single(result.Session.Items).Barcode);
        Assert.Equal(1000, result.Session.TotalMinor);
        Assert.True(result.Session.CanCheckout);
        await _factory.InDatabaseAsync(async db =>
        {
            var saved = await db.CartMovements.SingleAsync(item => item.Id == second.Movement.MovementId);
            Assert.Equal(result.Movement.MovementId, saved.ResolvedByMovementId);
            Assert.Equal("UNIQUE_WEIGHT_MATCH", saved.ReasonCode);
        });
    }

    [Fact]
    public async Task UnknownIngressBetweenQuestionsBelongsToTheSecondButNotTheFirst()
    {
        await ReportAsync([Enter("A"), Enter("D")], new(0, 200, true));
        await ReportAsync([Enter(null)], new(200, 300, true));
        var first = await ReportAsync([Exit("A")], new(300, 200, true));
        await ReportAsync([Enter(null)], new(200, 300, true));
        var second = await ReportAsync([Exit(null)], new(300, 200, true));
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(first.Movement.MovementId, []));
        Assert.Equal(100, result.Session.PendingWeightG);
        Assert.Equal(second.Movement.MovementId, result.Session.CurrentExitMovementId);
        Assert.Contains(result.Session.ExitChoices, choice => choice.SessionItemIds.Count == 0 && choice.PendingWeightG == 100);
        Assert.Equal(2500, result.Session.TotalMinor);
    }

    [Fact]
    public async Task UnknownIngressAfterBothQuestionsSurvivesTheirSettlement()
    {
        var initial = await ReportAsync([Enter("A"), Enter("D")], new(0, 200, true));
        var first = await ReportAsync([Exit(null)], new(200, 100, true));
        await ReportAsync([Exit(null)], new(100, 0, true));
        await ReportAsync([Enter(null)], new(0, 200, true));
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(first.Movement.MovementId, [initial.Session.Items.Single(item => item.Barcode == "A").Id]));
        Assert.Empty(result.Session.Items);
        Assert.Equal(200, result.Session.PendingWeightG);
        Assert.Null(result.Session.CurrentExitMovementId);
        Assert.Equal(0, result.Session.UnconfirmedExitWeightG);
        Assert.False(result.Session.CanCheckout);
    }

    [Fact]
    public async Task OneAnswerCanResolveSeveralLaterQuestionsWithoutRepeatedCharges()
    {
        var initial = await ReportAsync([Enter("A"), Enter("D"), Enter("B"), Enter("C")], new(0, 700, true));
        var first = await ReportAsync([Exit(null)], new(700, 600, true));
        await ReportAsync([Exit(null)], new(600, 400, true));
        await ReportAsync([Exit(null)], new(400, 100, true));
        var answer = await ChoiceAsync(first.Movement.MovementId, [initial.Session.Items.Single(item => item.Barcode == "A").Id]);
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session, answer);
        Assert.Equal("D", Assert.Single(result.Session.Items).Barcode);
        Assert.Equal(1500, result.Session.TotalMinor);
        Assert.Equal(3, result.Movement.Items.Count(item => item.Effect == "Removed"));
        Assert.True(result.Session.CanCheckout);
        var replay = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session, answer);
        Assert.Equal(result.Session.Version, replay.Session.Version);
    }

    [Fact]
    public async Task IdentifiedExitBehindAnOpenQuestionSettlesAutomaticallyInOrder()
    {
        var initial = await ReportAsync([Enter("A"), Enter("D"), Enter("B")], new(0, 400, true));
        var first = await ReportAsync([Exit(null)], new(400, 300, true));
        var later = await ReportAsync([Exit("B")], new(300, 100, true));
        Assert.Equal(4500, later.Session.TotalMinor);
        Assert.Equal(BasketState.Pending, later.Session.BasketState);
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(first.Movement.MovementId, [initial.Session.Items.Single(item => item.Barcode == "A").Id]));
        Assert.Equal("D", Assert.Single(result.Session.Items).Barcode);
        Assert.Equal(1500, result.Session.TotalMinor);
        Assert.True(result.Session.CanCheckout);
    }

    [Fact]
    public async Task ReenteringTheSameBarcodeCreatesANewPieceForLaterQuestionsOnly()
    {
        var initial = await ReportAsync([Enter("A"), Enter("D")], new(0, 200, true));
        var first = await ReportAsync([Exit(null)], new(200, 100, true));
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "A")).PriceMinor = 9999;
            await db.SaveChangesAsync();
        });
        await ReportAsync([Enter("A")], new(100, 200, true));
        await ReportAsync([Exit("A")], new(200, 100, true));
        await _cart.DisposeAsync();
        _cart = await ConnectAsync();
        Assert.Equal(first.Movement.MovementId, (await SnapshotAsync()).CurrentExitMovementId);
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(first.Movement.MovementId, [initial.Session.Items.Single(item => item.Barcode == "A").Id]));
        Assert.Equal(1500, result.Session.TotalMinor);
        Assert.True(result.Session.CanCheckout);
    }

    [Fact]
    public async Task AQueuedMixedExitKeepsTheIdentifiedSkuWhileResolvingItsBlindRemainder()
    {
        var initial = await ReportAsync([Enter("A"), Enter("D"), Enter("B"), Enter("C")], new(0, 700, true));
        var first = await ReportAsync([Exit(null)], new(700, 600, true));
        await ReportAsync([Exit("B"), Exit(null)], new(600, 300, true));
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(first.Movement.MovementId, [initial.Session.Items.Single(item => item.Barcode == "A").Id]));
        Assert.Equal("C", Assert.Single(result.Session.Items).Barcode);
        Assert.Equal(3000, result.Session.TotalMinor);
        Assert.True(result.Session.CanCheckout);
    }

    [Fact]
    public async Task AnEqualWeightChoiceCannotOverrideTheRecognizedPartOfAQueuedMixedExit()
    {
        var initial = await ReportAsync([Enter("A"), Enter("D"), Enter("B"), Enter("C")], new(0, 700, true));
        await ReportAsync([Enter(null)], new(700, 800, true));
        var first = await ReportAsync([Exit("A")], new(800, 700, true));
        var second = await ReportAsync([Exit("B"), Exit(null)], new(700, 400, true));
        var settled = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(first.Movement.MovementId, []));
        Assert.Equal(second.Movement.MovementId, settled.Session.CurrentExitMovementId);
        var b = initial.Session.Items.Single(item => item.Barcode == "B").Id;
        Assert.All(settled.Session.ExitChoices, choice => Assert.Contains(b, choice.SessionItemIds));
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(second.Movement.MovementId, [initial.Session.Items.Single(item => item.Barcode == "C").Id]));
        Assert.Equal(BasketState.NeedsStaff, result.Session.BasketState);
        Assert.Equal(7500, result.Session.TotalMinor);
    }

    [Fact]
    public async Task RepeatedEqualWeightPiecesRemainSeparateChoicesUntilEarlierAnswersConsumeThem()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "E")).WeightG = 100;
            await db.SaveChangesAsync();
        });
        var initial = await ReportAsync([Enter("A"), Enter("D"), Enter("E")], new(0, 300, true));
        var first = await ReportAsync([Exit(null)], new(300, 200, true));
        var second = await ReportAsync([Exit(null)], new(200, 100, true));
        await ReportAsync([Exit(null)], new(100, 0, true));
        var firstAnswer = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(first.Movement.MovementId, [initial.Session.Items.Single(item => item.Barcode == "A").Id]));
        Assert.Equal(second.Movement.MovementId, firstAnswer.Session.CurrentExitMovementId);
        Assert.Equal(2, firstAnswer.Session.ExitChoices.Count);
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(second.Movement.MovementId, [initial.Session.Items.Single(item => item.Barcode == "D").Id]));
        Assert.Empty(result.Session.Items);
        Assert.True(result.Session.CanCheckout);
    }

    [Fact]
    public async Task LaterRecognizedExitCanEliminateAnEarlierChoiceAndResolveBoth()
    {
        await ReportAsync([Enter("A"), Enter("D")], new(0, 200, true));
        var first = await ReportAsync([Exit(null)], new(200, 100, true));
        Assert.Equal(2, first.Session.ExitChoices.Count);
        var result = await ReportAsync([Exit("D")], new(100, 0, true));
        Assert.Empty(result.Session.Items);
        Assert.Empty(result.Session.PendingMovements);
        Assert.Equal(0, result.Session.TotalMinor);
        Assert.True(result.Session.CanCheckout);
    }

    [Fact]
    public async Task AUniqueLaterMixedInvoicePendingExitCanSettleAfterTheFirstAnswer()
    {
        var initial = await ReportAsync([Enter("A"), Enter("D"), Enter("B")], new(0, 400, true));
        await ReportAsync([Enter(null)], new(400, 500, true));
        var first = await ReportAsync([Exit(null)], new(500, 400, true));
        await ReportAsync([Exit(null)], new(400, 150, true));
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(first.Movement.MovementId, [initial.Session.Items.Single(item => item.Barcode == "A").Id]));
        Assert.Equal("D", Assert.Single(result.Session.Items).Barcode);
        Assert.Equal(50, result.Session.PendingWeightG);
        Assert.Equal(1500, result.Session.TotalMinor);
        Assert.Null(result.Session.CurrentExitMovementId);
        Assert.False(result.Session.CanCheckout);
    }

    [Fact]
    public async Task AQueuedRecognizedExitUsesPurchaseOrderDespiteALaterRemovalButton()
    {
        var initial = await ReportAsync([Enter("A"), Enter("D"), Enter("B")], new(0, 400, true));
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "B")).PriceMinor = 3000;
            await db.SaveChangesAsync();
        });
        var added = await ReportAsync([Enter("B")], new(400, 600, true));
        var newer = added.Session.Items.Single(item => item.Barcode == "B" && item.UnitPriceMinor == 3000);
        var first = await ReportAsync([Exit(null)], new(600, 500, true));
        await ReportAsync([Exit("B")], new(500, 300, true));
        await _cart.InvokeAsync<CartSummaryResponse>("RemoveSessionItem", _session, newer.Id);
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(first.Movement.MovementId, [initial.Session.Items.Single(item => item.Barcode == "A").Id]));
        Assert.Contains(result.Session.Items, item => item.Id == newer.Id);
        Assert.Equal(4500, result.Session.TotalMinor);
        Assert.False(result.Session.CanCheckout);
        Assert.True((await _cart.InvokeAsync<CartSummaryResponse>("CancelItemRemoval", _session, newer.Id)).CanCheckout);
    }

    [Fact]
    public async Task LaterExplicitUnitTargetRemainsAvailableWhenAnEarlierKnownExitHasDuplicateSkus()
    {
        var initial = await ReportAsync([Enter("A"), Enter("D"), Enter("B"), Enter("B")], new(0, 600, true));
        var target = initial.Session.Items.First(item => item.Barcode == "B").Id;
        var first = await ReportAsync([Exit(null)], new(600, 500, true));
        await ReportAsync([Exit("B")], new(500, 300, true));
        await ReportAsync([Exit("B") with { SessionItemId = target }], new(300, 100, true));
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(first.Movement.MovementId, [initial.Session.Items.Single(item => item.Barcode == "A").Id]));
        Assert.Equal("D", Assert.Single(result.Session.Items).Barcode);
        Assert.Equal(1500, result.Session.TotalMinor);
        Assert.True(result.Session.CanCheckout);
    }

    [Fact]
    public async Task EqualPricePiecesAreNotCollapsedBeforeCheckingTheLaterExplicitTarget()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "B")).WeightG = 100;
            await db.SaveChangesAsync();
        });
        var initial = await ReportAsync([Enter("A"), Enter("B"), Enter("B")], new(0, 300, true));
        var pieces = initial.Session.Items.Where(item => item.Barcode == "B").ToArray();
        var first = await ReportAsync([Exit(null)], new(300, 200, true));
        var later = await ReportAsync([Exit("B") with { SessionItemId = pieces[0].Id }], new(200, 100, true));
        Assert.Equal(first.Movement.MovementId, later.Session.CurrentExitMovementId);
        Assert.Equal(2, later.Session.ExitChoices.Count);
        Assert.Contains(later.Session.ExitChoices, choice => choice.SessionItemIds.Contains(pieces[1].Id));
        Assert.DoesNotContain(later.Session.ExitChoices, choice => choice.SessionItemIds.Contains(pieces[0].Id));
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(first.Movement.MovementId, [pieces[1].Id]));
        Assert.Equal("A", Assert.Single(result.Session.Items).Barcode);
        Assert.Equal(1000, result.Session.TotalMinor);
        Assert.True(result.Session.CanCheckout);
    }

    [Fact]
    public async Task AnImpossibleLaterExitRequestsStaffWithoutUndoingTheValidEarlierAnswer()
    {
        var initial = await ReportAsync([Enter("A"), Enter("D")], new(0, 200, true));
        var first = await ReportAsync([Exit(null)], new(200, 100, true));
        await ReportAsync([Exit(null)], new(100, 50, true));
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(first.Movement.MovementId, [initial.Session.Items.Single(item => item.Barcode == "A").Id]));
        Assert.Equal(BasketState.NeedsStaff, result.Session.BasketState);
        Assert.Equal("D", Assert.Single(result.Session.Items).Barcode);
        Assert.Equal(1500, result.Session.TotalMinor);
        Assert.False(result.Session.CanCheckout);
    }

    [Fact]
    public async Task IntervalObserverRecoversExactPendingAfterStandaloneEntryAndBlindExit()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.Products.SingleAsync()).WeightTolerancePercent = 3m;
            await db.SaveChangesAsync();
        });

        // 1. MILK (1000g +-3% => [970..1030], actual 1030g) enters alone -> Verified, Unc=0
        var first = await ReportAsync([Enter("MILK")], new(0, 1030, true));
        Assert.Equal(BasketState.Verified, first.Session.BasketState);
        var milkId = Assert.Single(first.Session.Items).Id;

        // 2. Unknown 100g enters alone -> Pending=100, Unc=0
        var second = await ReportAsync([Enter(null)], new(1030, 1130, true));
        Assert.Equal(100, second.Session.PendingWeightG);
        Assert.Equal(0, second.Session.PendingWeightUncertaintyG);

        // 3. MILK (1030g) leaves blindly -> shopper confirms MILK.
        // SettleExit temporarily predicts 70 +- 30 ([40..100]), then Interval Observer intersects with I_scale=[100..100].
        var blindExit = await ReportAsync([Exit(null)], new(1130, 100, true));
        var settled = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(blindExit.Movement.MovementId, [milkId]));
        Assert.Empty(settled.Session.Items);
        Assert.Equal(BasketState.Pending, settled.Session.BasketState);
        Assert.Equal(100, settled.Session.PendingWeightG);
        Assert.Equal(0, settled.Session.PendingWeightUncertaintyG);
    }

    [Fact]
    public async Task IntervalObserverCollapsesUncertaintyWhenHeavyItemExitsAndAutoClearsEmptyCart()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.Products.SingleAsync()).WeightTolerancePercent = 3m;
            await db.SaveChangesAsync();
        });

        // 1. MILK (actual 1030g) + unknown 100g enter together -> Pending=130 +- 30 ([100..160])
        var entered = await ReportAsync([Enter("MILK"), Enter(null)], new(0, 1130, true));
        Assert.Equal(130, entered.Session.PendingWeightG);
        Assert.Equal(30, entered.Session.PendingWeightUncertaintyG);

        // 2. Known MILK (1030g) exits -> scale reads 100g with empty invoice -> collapses directly to 100 +- 0 (not 130 +- 60!)
        var milkExited = await ReportAsync([Exit("MILK")], new(1130, 100, true));
        Assert.Empty(milkExited.Session.Items);
        Assert.Equal(BasketState.Pending, milkExited.Session.BasketState);
        Assert.Equal(100, milkExited.Session.PendingWeightG);
        Assert.Equal(0, milkExited.Session.PendingWeightUncertaintyG);

        // 3. Repeat with emptied 0g cart: MILK (1030g) + unknown (100g), unknown exits (Pending=30+-30), then MILK exits (0g) -> Verified!
        await ReportAsync([Exit(null)], new(100, 0, true)); // clear basket
        await ReportAsync([Enter("MILK"), Enter(null)], new(0, 1130, true));
        var unknownOut = await ReportAsync([Exit(null)], new(1130, 1030, true));
        Assert.Equal(30, unknownOut.Session.PendingWeightG);
        Assert.Equal(30, unknownOut.Session.PendingWeightUncertaintyG);

        var milkOut = await ReportAsync([Exit("MILK")], new(1030, 0, true));
        Assert.Empty(milkOut.Session.Items);
        Assert.Equal(0, milkOut.Session.PendingWeightG);
        Assert.Equal(0, milkOut.Session.PendingWeightUncertaintyG);
        Assert.Equal(BasketState.Verified, milkOut.Session.BasketState);
        Assert.True(milkOut.Session.CanCheckout);
    }

    [Fact]
    public async Task IntervalObserverPreventsUncertaintyInflationFromAllowingUnderweightVerifiedBasket()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.Products.SingleAsync()).WeightTolerancePercent = 3m;
            await db.SaveChangesAsync();
        });

        // Enter MILK1 + 100g unknown, MILK2 + 100g unknown, then exit both MILKs cleanly.
        await ReportAsync([Enter("MILK"), Enter(null)], new(0, 1100, true));
        await ReportAsync([Enter("MILK"), Enter(null)], new(1100, 2200, true));
        await ReportAsync([Exit("MILK")], new(2200, 1200, true));
        var afterExits = await ReportAsync([Exit("MILK")], new(1200, 200, true));
        // Previously Unc inflated to 120g; Interval Observer collapses it to exact 200 +- 0g!
        Assert.Equal(200, afterExits.Session.PendingWeightG);
        Assert.Equal(0, afterExits.Session.PendingWeightUncertaintyG);

        // Enter A (100g +- 3g), then blind exit all 300g (scale -> 0g).
        var withA = await ReportAsync([Enter("A")], new(200, 300, true));
        var aId = Assert.Single(withA.Session.Items).Id;
        var blindAll = await ReportAsync([Exit(null)], new(300, 0, true));

        // Because Unc is 0 (not 120), Pending-only [] is IMPOSSIBLE -> only [A + 200g Pending] is offered!
        var onlyChoice = Assert.Single(blindAll.Session.ExitChoices);
        Assert.Equal([aId], onlyChoice.SessionItemIds);
        Assert.Equal(200, onlyChoice.PendingWeightG);

        // Confirming [A] cleanly settles the cart to Verified with 0 items and 0 Pending.
        var confirmed = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(blindAll.Movement.MovementId, [aId]));
        Assert.Empty(confirmed.Session.Items);
        Assert.Equal(0, confirmed.Session.PendingWeightG);
        Assert.Equal(BasketState.Verified, confirmed.Session.BasketState);
        Assert.True(confirmed.Session.CanCheckout);

        // Direct CanCheckout guard check: underweight BasketWeightG with billed Inside item => CanCheckout == false
        var underweightSummary = new CartSummaryResponse(
            Guid.NewGuid(), CartId, null, null, "open", 1000, 1, DateTime.UtcNow,
            [new SessionItemDto(aId, Guid.NewGuid(), Guid.NewGuid(), "A", "أ", "A", null, 1000, 100, CartItemSource.Vision, DateTime.UtcNow)
            {
                BasketPresence = BasketPresence.Inside, WeightTolerancePercent = 3m
            }])
        {
            LastMovementSequence = 5,
            BasketWeightG = 0,
            BasketState = BasketState.Verified,
            PendingWeightG = 0
        };
        Assert.False(underweightSummary.CanCheckout);
    }

    [Fact]
    public async Task KnownUnbilledExitWithExtraUnexplainedMassAsksShopperInsteadOfAutoConsumingPending()
    {
        // Basket: A (100g) + Pending (200g) -> scale = 300g.
        var entered = await ReportAsync([Enter("A")], new(0, 100, true));
        var aId = Assert.Single(entered.Session.Items).Id;
        await ReportAsync([Enter(null)], new(100, 300, true));

        // Unbilled D (100g, not in invoice) + unseen A (100g) exit together (drop = 200g); camera only sees D.
        // Because D's 100g weight does NOT explain the full 200g drop, the server MUST ask the shopper ([] vs [A]).
        var combinedExit = await ReportAsync([Exit("D")], new(300, 100, true));
        Assert.Equal(BasketState.Pending, combinedExit.Session.BasketState);
        Assert.Equal(combinedExit.Movement.MovementId, combinedExit.Session.CurrentExitMovementId);
        Assert.Equal(2, combinedExit.Session.ExitChoices.Count);
        Assert.Contains(combinedExit.Session.ExitChoices, choice => choice.SessionItemIds.Count == 0 && choice.PendingWeightG == 200);
        Assert.Contains(combinedExit.Session.ExitChoices, choice => choice.SessionItemIds.SequenceEqual([aId]) && choice.PendingWeightG == 100);

        // Confirming [A] deducts A + 100g Pending (leaving 100g Pending on scale).
        var confirmed = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(combinedExit.Movement.MovementId, [aId]));
        Assert.Empty(confirmed.Session.Items);
        Assert.Equal(100, confirmed.Session.PendingWeightG);

        // Now when unbilled D (100g) leaves ALONE (drop = 100g matches D's weight range), it still auto-consumes Pending cleanly.
        var soloUnbilled = await ReportAsync([Exit("D")], new(100, 0, true));
        Assert.Equal(0, soloUnbilled.Session.PendingWeightG);
        Assert.Equal(BasketState.Verified, soloUnbilled.Session.BasketState);
        Assert.True(soloUnbilled.Session.CanCheckout);
    }

    [Fact]
    public async Task PartialGreedyReservationDoesNotRejectValidQueuedMultiItemIdentifiedExit()
    {
        // Basket: E (60g), A (100g), B (200g) + Pending (160g) -> scale = 520g.
        await ReportAsync([Enter("E"), Enter("A"), Enter("B")], new(0, 360, true));
        await ReportAsync([Enter(null)], new(360, 520, true));

        // Q0: blind 60g exit (opens question: [] vs [E]).
        var q0 = await ReportAsync([Exit(null)], new(520, 460, true));
        Assert.Equal(q0.Movement.MovementId, q0.Session.CurrentExitMovementId);

        // R1 (queued): identified Exit A (100g) + Exit B (200g) -> drop 300g.
        await ReportAsync([Exit("A"), Exit("B")], new(460, 160, true));

        // L1 (queued): identified unbilled Exit D (100g, not in invoice) -> drop 100g.
        await ReportAsync([Exit("D")], new(160, 60, true));

        // Shopper answers Q0 with [] (Pending drops 160g -> 100g).
        // R1 ([A, B], PendingPart = 0) and L1 (unbilled D = 100g Pending) MUST cascade cleanly to Verified (not NeedsStaff).
        var settled = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(q0.Movement.MovementId, []));
        Assert.Equal(BasketState.Verified, settled.Session.BasketState);
        Assert.Equal(0, settled.Session.PendingWeightG);
        Assert.Equal("E", Assert.Single(settled.Session.Items).Barcode);
        Assert.True(settled.Session.CanCheckout);
    }

    [Fact]
    public async Task ConfirmExitChoiceRejectsEmptySelectionWhenExitHadZeroPendingDespiteUncertainty()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.Products.SingleAsync()).WeightTolerancePercent = 3m;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "E")).WeightG = 20;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "A")).WeightG = 20;
            await db.SaveChangesAsync();
        });

        // Basket: MILK (1000g +- 30g) + E (20g) + A (20g) -> scale = 1040g, Pending = 0.
        await ReportAsync([Enter("MILK"), Enter("E"), Enter("A")], new(0, 1040, true));

        // Exit MILK + blind Exit(null) (20g): UnconfirmedExitWeightG = 20, ExitWeightUncertaintyG = 30, ExitPendingWeightG = 0.
        // Valid non-empty choices within 20 +- 30 are [E], [A], and [E, A] (never []).
        var exit = await ReportAsync([Exit("MILK"), Exit(null)], new(1040, 20, true));
        Assert.Equal(BasketState.Pending, exit.Session.BasketState);
        Assert.Equal(3, exit.Session.ExitChoices.Count);
        Assert.DoesNotContain(exit.Session.ExitChoices, choice => choice.SessionItemIds.Count == 0);

        // Manually submitting [] despite ExitPendingWeightG == 0 MUST freeze into NeedsStaff (never settle via +-30g uncertainty).
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(exit.Movement.MovementId, []));
        Assert.Equal(BasketState.NeedsStaff, result.Session.BasketState);
        Assert.Equal("EXIT_CHOICE_WEIGHT_MISMATCH", result.Movement.ReasonCode);
        Assert.False(result.Session.CanCheckout);
    }

    [Fact]
    public async Task IntervalObserverZeroCollapseAlsoClosesCurrentPendingMovementSoCheckoutIsNotDeadlocked()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            var product = await db.Products.SingleAsync();
            product.WeightTolerancePercent = 5m;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "A")).WeightG = 1000;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "B")).WeightG = 1000;
            await db.SaveChangesAsync();
        });

        // A (1000g +-5%, actual 950g) and B (1000g +-5%, actual 950g) enter cleanly -> scale = 1900g.
        await ReportAsync([Enter("A")], new(0, 950, true));
        await ReportAsync([Enter("B")], new(950, 1900, true));

        // Exit A (950g) + phantom Enter(UNKNOWN) -> Processor adds temporary Pending=50+-50 on current movement,
        // then Interval Observer immediately collapses Pending to 0 (I_scale=[0..0] for B@950g).
        // Current movement MUST NOT remain zombie NeedsConfirmation blocking checkout/payment.
        var result = await ReportAsync([Exit("A"), Enter("UNKNOWN-SKU")], new(1900, 950, true));
        Assert.Equal(BasketState.Verified, result.Session.BasketState);
        Assert.Equal(0, result.Session.PendingWeightG);
        Assert.Empty(result.Session.PendingMovements);
        Assert.Equal("Accepted", result.Movement.Status);
        Assert.True(result.Session.CanCheckout);
        var closed = await _cart.InvokeAsync<CartSummaryResponse>("CloseSession", _session);
        Assert.Equal("closed", closed.Status);
    }

    [Fact]
    public async Task KnownInvoiceExitCombinedWithSmallUnseenPendingEmptiesToVerifiedInsteadOfNeedsStaff()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.Products.SingleAsync()).WeightTolerancePercent = 3m;
            await db.SaveChangesAsync();
        });

        // MILK (1000g +-3%, exact 1000g) + small unknown item (20g) enter -> Pending = 20 +- 0g.
        await ReportAsync([Enter("MILK")], new(0, 1000, true));
        var withPending = await ReportAsync([Enter(null)], new(1000, 1020, true));
        Assert.Equal(20, withPending.Session.PendingWeightG);

        // Shopper removes MILK + unseen 20g together, emptying the scale to 0g (camera only sees Exit MILK).
        // One-sided lower-bound update lets I_delta=[0..20] intersect I_scale=[0..0] cleanly to Verified!
        var emptied = await ReportAsync([Exit("MILK")], new(1020, 0, true));
        Assert.Equal(BasketState.Verified, emptied.Session.BasketState);
        Assert.Equal(0, emptied.Session.PendingWeightG);
        Assert.Equal(0, emptied.Session.PendingWeightUncertaintyG);
        Assert.Empty(emptied.Session.Items);
        Assert.True(emptied.Session.CanCheckout);
    }

    [Fact]
    public async Task SettlingEarlierPendingExitPreservesUncertaintyForLaterQueuedPendingExit()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            var category = await db.Categories.SingleAsync();
            var tolProduct = new Product { Id = Guid.NewGuid(), CategoryId = category.Id, NameAr = "تسامح", NameEn = "Tol", WeightTolerancePercent = 5m };
            db.Products.Add(tolProduct);
            db.ProductVariants.Add(new ProductVariant
            {
                Id = Guid.NewGuid(), ProductId = tolProduct.Id, Barcode = "HEAVY", WeightG = 1000, PriceMinor = 4000
            });
            await db.SaveChangesAsync();
        });

        // C=100g (0% tol), HEAVY=1000g +-5% (actual 950g) + 150g unknown -> Pending = 100 +- 50 (true unknown = 150g).
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "C")).WeightG = 100;
            await db.SaveChangesAsync();
        });
        await ReportAsync([Enter("C")], new(0, 100, true));
        var entered = await ReportAsync([Enter("HEAVY"), Enter(null)], new(100, 1200, true));
        Assert.Equal(100, entered.Session.PendingWeightG);
        Assert.Equal(50, entered.Session.PendingWeightUncertaintyG);

        // Blind exit 100g (M3 stays open: [] vs [C]) followed by blind exit 50g (M4 queued behind M3).
        var m3 = await ReportAsync([Exit(null)], new(1200, 1100, true));
        Assert.Equal(m3.Movement.MovementId, m3.Session.CurrentExitMovementId);
        await ReportAsync([Exit(null)], new(1100, 1050, true));

        // Confirming M3 = [] leaves M4 with nominal Pending=0 but preserved uncertainty +-50g -> M4 settles cleanly!
        var settled = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(m3.Movement.MovementId, []));
        Assert.Equal(BasketState.Verified, settled.Session.BasketState);
        Assert.Equal(0, settled.Session.PendingWeightG);
        Assert.Equal(2, settled.Session.Items.Count);
        Assert.True(settled.Session.CanCheckout);
    }

    [Fact]
    public async Task SelectionLeavesLaterEvidenceIncludesPropagatedSettlementUncertaintyForLaterQueuedExit()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            var category = await db.Categories.SingleAsync();
            var tolProduct = new Product { Id = Guid.NewGuid(), CategoryId = category.Id, NameAr = "تسامح", NameEn = "Tol", WeightTolerancePercent = 5m };
            db.Products.Add(tolProduct);
            db.ProductVariants.AddRange(
                new ProductVariant { Id = Guid.NewGuid(), ProductId = tolProduct.Id, Barcode = "H1", WeightG = 1000, PriceMinor = 4000 },
                new ProductVariant { Id = Guid.NewGuid(), ProductId = tolProduct.Id, Barcode = "U1", WeightG = 500, PriceMinor = 2000 });
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "C")).WeightG = 525;
            await db.SaveChangesAsync();
        });

        // H1 (1000g +-50g, actual 1025g) + C (525g, 0% tol) + unbilled U1 (500g +-25g, actual 500g) -> scale = 2050g.
        var initial = await ReportAsync([Enter("H1"), Enter("C")], new(0, 1550, true));
        var h1Id = initial.Session.Items.Single(item => item.Barcode == "H1").Id;
        await ReportAsync([Enter(null)], new(1550, 2050, true));

        // M3: blind exit 1025g (H1), M4: identified unbilled Exit("U1") 500g.
        var m3 = await ReportAsync([Exit(null)], new(2050, 1025, true));
        var m4 = await ReportAsync([Exit("U1")], new(1025, 525, true));
        // Because settling M3=[H1] propagates +-50g uncertainty to M4 (475+50=525>=500), M3 must stay Pending with [H1], NOT NO_EXIT_MATCH!
        Assert.Equal(BasketState.Pending, m4.Session.BasketState);
        Assert.Contains(m4.Session.ExitChoices, choice => choice.SessionItemIds.SequenceEqual([h1Id]));

        var settled = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(m3.Movement.MovementId, [h1Id]));
        Assert.Equal(BasketState.Verified, settled.Session.BasketState);
        Assert.Equal("C", Assert.Single(settled.Session.Items).Barcode);
        Assert.True(settled.Session.CanCheckout);
    }

    [Fact]
    public async Task GreedyRequiredLockFallsBackWhenDuplicateBarcodeUnitsHaveDifferentWeightSnapshots()
    {
        // Enter A (100g), D (100g), and MILK (500g).
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "MILK")).WeightG = 500;
            await db.SaveChangesAsync();
        });
        var first = await ReportAsync([Enter("A"), Enter("D"), Enter("MILK")], new(0, 700, true));
        var aId = first.Session.Items.Single(item => item.Barcode == "A").Id;
        var milk500Id = first.Session.Items.Single(item => item.Barcode == "MILK").Id;

        // Catalog updates MILK weight to 600g; shopper adds a second MILK (600g snapshot).
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "MILK")).WeightG = 600;
            await db.SaveChangesAsync();
        });
        var addedMilk = await ReportAsync([Enter("MILK")], new(700, 1300, true));
        var milk600Id = addedMilk.Session.Items.Single(item => item.Barcode == "MILK" && item.Id != milk500Id).Id;
        var dId = first.Session.Items.Single(item => item.Barcode == "D").Id;

        // Open blind exit (100g -> A vs D), then queued identified Exit("MILK") dropping 600g.
        var blind = await ReportAsync([Exit(null)], new(1300, 1200, true));
        var milkExit = await ReportAsync([Exit("MILK")], new(1200, 600, true));

        // Confirming blind exit [A] must NOT fail NO_EXIT_MATCH; both [milk600] (600g) and [milk500 + D] (500g + 100g)
        // are physically valid explanations of the 600g drop and are offered cleanly to the shopper.
        var afterBlind = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(blind.Movement.MovementId, [aId]));
        Assert.Equal(BasketState.Pending, afterBlind.Session.BasketState);
        Assert.Equal(milkExit.Movement.MovementId, afterBlind.Session.CurrentExitMovementId);
        Assert.Contains(afterBlind.Session.ExitChoices, choice => choice.SessionItemIds.SequenceEqual([milk600Id]));
        Assert.Contains(afterBlind.Session.ExitChoices, choice =>
            choice.SessionItemIds.Count == 2 && choice.SessionItemIds.Contains(milk500Id) && choice.SessionItemIds.Contains(dId));

        var settled = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(milkExit.Movement.MovementId, [milk600Id]));
        Assert.Equal(BasketState.Verified, settled.Session.BasketState);
        Assert.Contains(settled.Session.Items, item => item.Id == milk500Id);
        Assert.Equal(2, settled.Session.Items.Count);
        Assert.True(settled.Session.CanCheckout);
    }

    [Fact]
    public async Task IdenticalSkuSubsetsDoNotExhaustExitSearchBudget()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "A")).WeightG = 60;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "E")).WeightG = 55;
            await db.SaveChangesAsync();
        });

        // 18 identical 60g items (1080g) + 6 identical 55g items (330g) -> scale = 1410g.
        var enters = Enumerable.Repeat(Enter("A"), 18).Concat(Enumerable.Repeat(Enter("E"), 6)).ToList();
        await ReportAsync(enters, new(0, 1410, true));

        // Blind exit of all 6 x 55g items (330g): sibling deduplication resolves uniquely in milliseconds instead of hitting 10,000 steps.
        var exited = await ReportAsync([Exit(null)], new(1410, 1080, true));
        Assert.Equal(BasketState.Verified, exited.Session.BasketState);
        Assert.Equal(18, exited.Session.Items.Count);
        Assert.All(exited.Session.Items, item => Assert.Equal("A", item.Barcode));
        Assert.True(exited.Session.CanCheckout);
    }

    [Fact]
    public async Task ChainedQueuedExitsCannotReuseTheSamePendingUncertaintyIndefinitely()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            var product = await db.Products.SingleAsync();
            product.WeightTolerancePercent = 3m;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "A")).WeightG = 1000;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "B")).WeightG = 200;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "D")).WeightG = 200;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "MILK")).WeightG = 5000;
            await db.SaveChangesAsync();
        });

        // Two 1000g items + 70g unknown -> Pending = 70 +- 60 (max possible Pending = 130g).
        await ReportAsync([Enter("A"), Enter("A")], new(0, 2070, true));
        var withHeavy = await ReportAsync([Enter("MILK"), Enter("B"), Enter("D")], new(2070, 7470, true));
        var bId = withHeavy.Session.Items.Single(item => item.Barcode == "B").Id;

        // M3 opens queue (-200g -> [B] vs [D]); M4 (-70g), M5 (-60g), M6 (-60g), M7 (-60g) queue behind it (total 250g > 136g!).
        var m3 = await ReportAsync([Exit(null)], new(7470, 7270, true));
        await ReportAsync([Exit(null)], new(7270, 7200, true));
        await ReportAsync([Exit(null)], new(7200, 7140, true));
        await ReportAsync([Exit(null)], new(7140, 7080, true));
        await ReportAsync([Exit(null)], new(7080, 7020, true));

        // Confirming M3=[B] settles M4 (70g) and M5 (60g -> exhausts remaining uncertainty), then M6 (60g) MUST fail with NO_EXIT_MATCH!
        var result = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(m3.Movement.MovementId, [bId]));
        Assert.Equal(BasketState.NeedsStaff, result.Session.BasketState);
        Assert.Equal("NO_EXIT_MATCH", result.Session.StaffRequestReason);
        Assert.False(result.Session.CanCheckout);
    }

    [Fact]
    public async Task RepeatedKnownInvoiceExitsNeverDriftPendingUpperBoundUpward()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            var product = await db.Products.SingleAsync();
            product.WeightTolerancePercent = 3m;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "MILK")).WeightG = 5000;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "B")).WeightG = 195;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "C")).WeightG = 300;
            await db.SaveChangesAsync();
        });

        await ReportAsync([Enter("MILK"), Enter("B")], new(0, 5195, true));
        await ReportAsync([Enter(null)], new(5195, 5295, true)); // Pending = 100 +- 0g

        // Repeat 20 cycles of Enter C (+292g) and Exit C (-292g, odd maxUnseenPending=1).
        CartMovementResult latest = null!;
        for (var i = 0; i < 20; i++)
        {
            await ReportAsync([Enter("C")], new(5295, 5587, true));
            latest = await ReportAsync([Exit("C")], new(5587, 5295, true));
            Assert.True(latest.Session.PendingWeightG + latest.Session.PendingWeightUncertaintyG <= 100);
        }

        // Removing B (195g) blindly must NEVER offer [] because Pending upper bound stayed capped at 100g (< 195g).
        var blindB = await ReportAsync([Exit(null)], new(5295, 5100, true));
        Assert.DoesNotContain(blindB.Session.ExitChoices, choice => choice.SessionItemIds.Count == 0);
    }

    [Fact]
    public async Task SiblingDeduplicationDoesNotSkipUnitWithDifferentBarcodeAfterMidSessionCatalogRename()
    {
        // Enter A (100g), rename catalog barcode "A" -> "A-NEW", enter second unit ("A-NEW", same VariantId/weight/price), plus 100g Pending.
        await ReportAsync([Enter("A")], new(0, 100, true));
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "A")).Barcode = "A-NEW";
            await db.SaveChangesAsync();
        });
        var second = await ReportAsync([Enter("A-NEW")], new(100, 200, true));
        var renamedUnitId = second.Session.Items.Single(item => item.Barcode == "A-NEW").Id;
        await ReportAsync([Enter(null)], new(200, 300, true));

        // Identified Exit("A-NEW") (100g) must offer BOTH [] and [renamedUnitId], NOT wrongly auto-settle as PendingOnly!
        var exit = await ReportAsync([Exit("A-NEW")], new(300, 200, true));
        Assert.Equal(BasketState.Pending, exit.Session.BasketState);
        Assert.Equal(exit.Movement.MovementId, exit.Session.CurrentExitMovementId);
        Assert.Contains(exit.Session.ExitChoices, choice => choice.SessionItemIds.Count == 0);
        Assert.Contains(exit.Session.ExitChoices, choice => choice.SessionItemIds.SequenceEqual([renamedUnitId]));
    }

    [Fact]
    public async Task RequiresInvoiceUnitUsesObservationWeightSoMidSessionWeightReductionAllowsUnbilledPendingExit()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.Products.SingleAsync()).WeightTolerancePercent = 3m;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "A")).WeightG = 500;
            await db.SaveChangesAsync();
        });

        var initial = await ReportAsync([Enter("A")], new(0, 500, true));
        var oldAId = Assert.Single(initial.Session.Items).Id;

        // Catalog reduces A's weight from 500g to 200g; unbilled 200g pack enters blindly then exits recognized as "A".
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "A")).WeightG = 200;
            await db.SaveChangesAsync();
        });
        await ReportAsync([Enter(null)], new(500, 700, true));
        var exit = await ReportAsync([Exit("A")], new(700, 500, true));

        Assert.Equal(BasketState.Verified, exit.Session.BasketState);
        Assert.Equal(0, exit.Session.PendingWeightG);
        Assert.Equal(oldAId, Assert.Single(exit.Session.Items).Id);
        Assert.True(exit.Session.CanCheckout);
    }

    [Fact]
    public async Task SettleExitExactIntervalSubtractionPreventsContinuityErrorAndGhostPendingOnEmptyCart()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            var product = await db.Products.SingleAsync();
            product.WeightTolerancePercent = 5m;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "MILK")).WeightG = 1000;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "A")).WeightG = 50;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "B")).WeightG = 200;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "E")).WeightG = 30;
            await db.SaveChangesAsync();
        });

        // Part A: S(1000g +-5%, actual 1050) + A(50g) + 50g unknown; M3 blind exits S, M4 blind exits 50g.
        // Confirming M3=[S] must preserve Pending uncertainty [0..50] so an honest Enter B(200g) does NOT fail WEIGHT_CONTINUITY_MISMATCH.
        var init = await ReportAsync([Enter("MILK"), Enter("A")], new(0, 1100, true));
        var milkId = init.Session.Items.Single(item => item.Barcode == "MILK").Id;
        var aId = init.Session.Items.Single(item => item.Barcode == "A").Id;
        await ReportAsync([Enter(null)], new(1100, 1150, true));
        var m3 = await ReportAsync([Exit(null)], new(1150, 100, true));
        var m4 = await ReportAsync([Exit(null)], new(100, 50, true));
        await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(m3.Movement.MovementId, [milkId]));

        var enterB = await ReportAsync([Enter("B")], new(50, 250, true));
        Assert.Equal(BasketState.Pending, enterB.Session.BasketState);
        Assert.NotEqual("WEIGHT_CONTINUITY_MISMATCH", enterB.Movement.ReasonCode);
        var clearM4 = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(m4.Movement.MovementId, [aId]));
        await ReportAsync([Exit("B")], new(250, 50, true));
        var clearAll = await ReportAsync([Exit(null)], new(50, 0, true));
        Assert.Equal(BasketState.Verified, clearAll.Session.BasketState);

        // Part B: 4 chained blind exits emptying cart to 0g must NOT leave ghost Pending causing BASKET_WEIGHT_MISMATCH.
        await ReportAsync([Enter("E")], new(0, 32, true));
        await ReportAsync([Enter(null)], new(32, 115, true));
        var q1 = await ReportAsync([Exit(null)], new(115, 32, true));
        await ReportAsync([Exit(null)], new(32, 0, true));
        await ReportAsync([Enter(null)], new(0, 3, true));
        await ReportAsync([Exit(null)], new(3, 0, true));
        await ReportAsync([Enter(null)], new(0, 32, true));
        await ReportAsync([Exit(null)], new(32, 0, true));

        var emptied = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(q1.Movement.MovementId, []));
        Assert.Equal(BasketState.Verified, emptied.Session.BasketState);
        Assert.Equal(0, emptied.Session.PendingWeightG);
        Assert.Empty(emptied.Session.Items);
        Assert.True(emptied.Session.CanCheckout);
    }

    [Fact]
    public async Task PropagatePendingToLaterNeverInflatesPendingHeadroomWhenUnderweightItemsExit()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            var product = await db.Products.SingleAsync();
            product.WeightTolerancePercent = 5m;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "MILK")).WeightG = 1000;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "A")).WeightG = 100;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "C")).WeightG = 2000;
            await db.SaveChangesAsync();
        });

        // Two underweight 960g MILKs + A(100g) + C(2090g) + only 20g unknown Pending.
        var init = await ReportAsync([Enter("MILK"), Enter("MILK"), Enter("A"), Enter("C")], new(0, 4110, true));
        var milks = init.Session.Items.Where(item => item.Barcode == "MILK").Select(item => item.Id).ToArray();
        await ReportAsync([Enter(null)], new(4110, 4130, true));

        // Blind exits of both 960g MILKs followed by identified Exit("A") (100g).
        var m3 = await ReportAsync([Exit(null)], new(4130, 3170, true));
        await ReportAsync([Exit(null)], new(3170, 2210, true));
        await ReportAsync([Exit("A")], new(2210, 2110, true));

        // Confirming M3=[milk0] cascades M4=[milk1] AND must keep M5's Pending capped at 20g (< 95g) so A auto-removes cleanly!
        var settled = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(m3.Movement.MovementId, [milks[0]]));
        Assert.Equal(BasketState.Pending, settled.Session.BasketState);
        Assert.Null(settled.Session.CurrentExitMovementId);
        Assert.DoesNotContain(settled.Session.Items, item => item.Barcode == "A");
        Assert.Equal("C", Assert.Single(settled.Session.Items).Barcode);
    }

    [Fact]
    public async Task SimultaneousHeavyEnterWithPositiveToleranceAndLighterExitQueuesCleanlyWhilePendingExists()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            var product = await db.Products.SingleAsync();
            product.WeightTolerancePercent = 5m;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "A")).WeightG = 50;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "MILK")).WeightG = 1000;
            await db.SaveChangesAsync();
        });

        var init = await ReportAsync([Enter("A")], new(0, 50, true));
        var aId = Assert.Single(init.Session.Items).Id;
        await ReportAsync([Enter(null)], new(50, 150, true)); // Pending = 100g

        // Enter MILK (1000g +-5%, actual 1050g) + Exit A (50g) -> net delta = +1000g -> remainder = 0, unc = 50 ([0..50]).
        var swap = await ReportAsync([Enter("MILK"), Exit("A")], new(150, 1150, true));
        Assert.Equal(BasketState.Pending, swap.Session.BasketState);
        Assert.Equal(swap.Movement.MovementId, swap.Session.CurrentExitMovementId);
        Assert.Contains(swap.Session.ExitChoices, choice => choice.SessionItemIds.SequenceEqual([aId]));

        // Confirming [A] cleanly removes A while keeping MILK inside.
        var confirmed = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(swap.Movement.MovementId, [aId]));
        Assert.Equal(BasketState.Pending, confirmed.Session.BasketState);
        Assert.Null(confirmed.Session.CurrentExitMovementId);
        Assert.Equal("MILK", Assert.Single(confirmed.Session.Items).Barcode);
    }

    [Fact]
    public async Task SelectionLeavesLaterEvidenceDoesNotDoubleSpendPendingAcrossMultiObservationLaterExit()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.Products.SingleAsync()).WeightTolerancePercent = 5m;
            await db.SaveChangesAsync();
        });

        var init = await ReportAsync([Enter("A"), Enter("D")], new(0, 200, true));
        var aId = init.Session.Items.Single(item => item.Barcode == "A").Id;
        var dId = init.Session.Items.Single(item => item.Barcode == "D").Id;
        await ReportAsync([Enter(null)], new(200, 300, true)); // Pending = 100g

        // M3: blind exit 100g (D), M4: identified Exit("A") + Exit("A") (200g -> needs invoice A + 100g Pending).
        var m3 = await ReportAsync([Exit(null)], new(300, 200, true));
        var m4 = await ReportAsync([Exit("A"), Exit("A")], new(200, 0, true));

        // M3 MUST reject [A] (because M4 cannot draw 190g from 100g Pending) and offer only [D] (never [A])!
        Assert.DoesNotContain(m4.Session.ExitChoices, choice => choice.SessionItemIds.SequenceEqual([aId]));
        Assert.Contains(m4.Session.ExitChoices, choice => choice.SessionItemIds.SequenceEqual([dId]));

        var settled = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(m3.Movement.MovementId, [dId]));
        Assert.Equal(BasketState.Verified, settled.Session.BasketState);
        Assert.Empty(settled.Session.Items);
        Assert.True(settled.Session.CanCheckout);
    }

    [Fact]
    public async Task UntargetedEarlierExitPrefersNonDistinguishedSiblingOverLaterExplicitTarget()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.Products.SingleAsync()).WeightTolerancePercent = 5m;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "E")).WeightG = 50;
            await db.SaveChangesAsync();
        });

        var init = await ReportAsync([Enter("A"), Enter("A"), Enter("E")], new(0, 250, true));
        var aItems = init.Session.Items.Where(item => item.Barcode == "A").OrderBy(item => item.AddedAt).ThenBy(item => item.Id).ToArray();
        var a1 = aItems[0].Id;
        var a2 = aItems[1].Id;
        await ReportAsync([Enter(null)], new(250, 300, true)); // Pending = 50g

        // M3: untargeted Exit("A") + 50g unseen Pending -> drop 150g.
        var m3 = await ReportAsync([Exit("A")], new(300, 150, true));
        await ReportAsync([Enter(null)], new(150, 200, true)); // +50g Pending -> 100g

        // M5: Exit("A", Target=a1) + unseen 50g -> drop 150g.
        var m5 = await ReportAsync([Exit("A") with { SessionItemId = a1 }, Exit(null)], new(200, 50, true));

        // M3 must offer [a2] (leaving a1 for M5!) and confirming [a2] advances cleanly to M5 (NOT NO_EXIT_MATCH!),
        // where M5 offers both [a1] (+50g Pending) and [a1, E] (+0g Pending).
        Assert.Contains(m5.Session.ExitChoices, choice => choice.SessionItemIds.SequenceEqual([a2]));
        var afterM3 = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(m3.Movement.MovementId, [a2]));
        Assert.Equal(BasketState.Pending, afterM3.Session.BasketState);
        Assert.Equal(m5.Movement.MovementId, afterM3.Session.CurrentExitMovementId);
        Assert.Contains(afterM3.Session.ExitChoices, choice => choice.SessionItemIds.SequenceEqual([a1]));

        var settled = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(m5.Movement.MovementId, [a1]));
        Assert.Null(settled.Session.CurrentExitMovementId);
        Assert.NotEqual(BasketState.NeedsStaff, settled.Session.BasketState);
        Assert.Equal("E", Assert.Single(settled.Session.Items).Barcode);
        // Because A1/A2 each had +-5g tolerance and E (50g +-3g) remains on the scale, up to 3g unknown could still sit with a 47g E;
        // once E leaves (scale=0g), the Interval Observer proves [0..0] and restores Verified cleanly.
        Assert.True(settled.Session.PendingWeightG + settled.Session.PendingWeightUncertaintyG <= 3);

        var emptied = await ReportAsync([Exit("E")], new(50, 0, true));
        Assert.Equal(BasketState.Verified, emptied.Session.BasketState);
        Assert.Empty(emptied.Session.Items);
        Assert.Equal(0, emptied.Session.PendingWeightG);
        Assert.True(emptied.Session.CanCheckout);
    }

    [Fact]
    public async Task SimultaneousHeavyUnderweightKnownEnterAndLightUnknownEnterRecordsPendingInsteadOfNeedsStaff()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            var product = await db.Products.SingleAsync();
            product.WeightTolerancePercent = 5m;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "MILK")).WeightG = 1000;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "E")).WeightG = 25;
            await db.SaveChangesAsync();
        });

        // MILK (1000g +-5%, physical 960g) + weak Enter E (25g, conf 0.50f) in one movement -> actual 985, remainder = -15, unc = 50 ([0..35]).
        var entered = await ReportAsync([Enter("MILK"), Enter("E") with { Confidence = 0.50f }], new(0, 985, true));
        Assert.Equal(BasketState.Pending, entered.Session.BasketState);
        Assert.Equal("MILK", Assert.Single(entered.Session.Items).Barcode);
        Assert.True(entered.Session.PendingWeightG > 0);
        Assert.True(entered.Session.PendingWeightG + entered.Session.PendingWeightUncertaintyG <= 35);

        // Exiting MILK (960g) and the 25g unknown empties the cart cleanly back to Verified.
        await ReportAsync([Exit("MILK")], new(985, 25, true));
        var emptied = await ReportAsync([Exit(null)], new(25, 0, true));
        Assert.Equal(BasketState.Verified, emptied.Session.BasketState);
        Assert.Empty(emptied.Session.Items);
        Assert.Equal(0, emptied.Session.PendingWeightG);
        Assert.True(emptied.Session.CanCheckout);
    }

    [Fact]
    public async Task EarlierUntargetedExitWhilePendingExistsNeverStealsUnitTargetedByLaterQueuedExit()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.Products.SingleAsync()).WeightTolerancePercent = 3m;
            await db.SaveChangesAsync();
        });

        // Two identical B (200g +-3%) units (unit1 oldest, unit2 newer) + 500g Pending.
        var init = await ReportAsync([Enter("B"), Enter("B")], new(0, 400, true));
        var bUnits = init.Session.Items.OrderBy(item => item.AddedAt).ThenBy(item => item.Id).ToArray();
        var unit1 = bUnits[0].Id;
        var unit2 = bUnits[1].Id;
        await ReportAsync([Enter(null)], new(400, 900, true));

        // q1: untargeted Exit("B") (200g); q2: explicitly targeted Exit("B", Target = unit1) (200g).
        var q1 = await ReportAsync([Exit("B")], new(900, 700, true));
        var q2 = await ReportAsync([Exit("B") with { SessionItemId = unit1 }], new(700, 500, true));

        // q1 MUST offer [unit2] and MUST NOT offer [unit1] (reserved for q2 even while Pending > 0).
        Assert.DoesNotContain(q2.Session.ExitChoices, choice => choice.SessionItemIds.SequenceEqual([unit1]));
        Assert.Contains(q2.Session.ExitChoices, choice => choice.SessionItemIds.SequenceEqual([unit2]));

        // Confirming q1=[unit2] automatically settles q2=[unit1] cleanly without NO_EXIT_MATCH.
        var settled = await _cart.InvokeAsync<CartMovementResult>("ConfirmExitChoice", _session,
            await ChoiceAsync(q1.Movement.MovementId, [unit2]));
        Assert.Equal(BasketState.Pending, settled.Session.BasketState);
        Assert.Null(settled.Session.CurrentExitMovementId);
        Assert.Empty(settled.Session.Items);
        Assert.Equal(500, settled.Session.PendingWeightG);
    }

    [Fact]
    public void KnownUnbilledShortCircuitRespectsLaterQueuedEvidenceAndDoesNotForcePendingOnlyWhenEmpty()
    {
        var sessionId = Guid.NewGuid();
        var vA = Guid.NewGuid();
        var vB = Guid.NewGuid();
        var vC = Guid.NewGuid();
        var invoice = new List<SessionItem>
        {
            new() { Id = Guid.NewGuid(), SessionId = sessionId, VariantId = vA, Barcode = "A", UnitPriceMinor = 1000,
                ExpectedWeightG = 100, WeightTolerancePercent = 3m, BasketPresence = BasketPresence.Inside, PlacementSequence = 1 }
        };
        var q1 = new CartMovement
        {
            Id = Guid.NewGuid(), SessionId = sessionId, Sequence = 2, Status = CartMovementStatus.NeedsConfirmation,
            UnconfirmedExitWeightG = 250, ExitPendingWeightG = 400,
            Items = [new CartMovementItem { Id = Guid.NewGuid(), Action = CartItemAction.Exit, Effect = CartItemEffect.None,
                VariantId = vB, DetectedBarcode = "B", ExpectedWeightG = 250, WeightTolerancePercent = 3m }]
        };
        var q2 = new CartMovement
        {
            Id = Guid.NewGuid(), SessionId = sessionId, Sequence = 3, Status = CartMovementStatus.NeedsConfirmation,
            UnconfirmedExitWeightG = 300, ExitPendingWeightG = 400,
            Items = [new CartMovementItem { Id = Guid.NewGuid(), Action = CartItemAction.Exit, Effect = CartItemEffect.None,
                VariantId = vC, DetectedBarcode = "C", ExpectedWeightG = 300, WeightTolerancePercent = 3m }]
        };

        var result = CartExitQueue.Find(invoice, q1, [q1, q2]);
        Assert.Empty(result.Choices);
        Assert.False(result.PendingOnly);
    }

    [Fact]
    public async Task SelectionMatchesIdentificationUsesMatchedSessionItemSnapshotWeightAfterCatalogWeightIncrease()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.Products.SingleAsync()).WeightTolerancePercent = 3m;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "A")).WeightG = 500;
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "B")).WeightG = 300;
            await db.SaveChangesAsync();
        });

        await ReportAsync([Enter("A"), Enter("B")], new(0, 800, true));

        // Catalog updates A's weight from 500g to 800g mid-session.
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.ProductVariants.SingleAsync(item => item.Barcode == "A")).WeightG = 800;
            await db.SaveChangesAsync();
        });

        // Shopper removes both old A (500g) and B (300g) -> scale drops 800 -> 0 while camera sees Exit("A") only.
        // Using matched snapshot weight (500g) instead of post-edit 800g lets [A, B] resolve cleanly instead of NO_EXIT_MATCH!
        var exited = await ReportAsync([Exit("A")], new(800, 0, true));
        Assert.Equal(BasketState.Verified, exited.Session.BasketState);
        Assert.Empty(exited.Session.Items);
        Assert.True(exited.Session.CanCheckout);
    }

    [Fact]
    public void DistinctWeightDuplicateBarcodeSiblingsAreBothEnumeratedInsteadOfGreedyLockingOldest()
    {
        var sessionId = Guid.NewGuid();
        var variantId = Guid.NewGuid();
        var oldUnit = new SessionItem
        {
            Id = Guid.NewGuid(), SessionId = sessionId, VariantId = variantId, Barcode = "B3",
            UnitPriceMinor = 400, ExpectedWeightG = 500, WeightTolerancePercent = 5m,
            BasketPresence = BasketPresence.Inside, PlacementSequence = 1, AddedAt = DateTime.UtcNow.AddMinutes(-2)
        };
        var newUnit = new SessionItem
        {
            Id = Guid.NewGuid(), SessionId = sessionId, VariantId = variantId, Barcode = "B3",
            UnitPriceMinor = 400, ExpectedWeightG = 571, WeightTolerancePercent = 0m,
            BasketPresence = BasketPresence.Inside, PlacementSequence = 2, AddedAt = DateTime.UtcNow.AddMinutes(-1)
        };
        var report = new CartMovement
        {
            Id = Guid.NewGuid(), SessionId = sessionId, Sequence = 3, Status = CartMovementStatus.NeedsConfirmation,
            UnconfirmedExitWeightG = 600, ExitWeightUncertaintyG = 57,
            ExitPendingWeightG = 3, ExitPendingUncertaintyG = 19,
            Items = [new CartMovementItem { Id = Guid.NewGuid(), Action = CartItemAction.Exit, Effect = CartItemEffect.None,
                VariantId = variantId, DetectedBarcode = "B3", ExpectedWeightG = 571, WeightTolerancePercent = 0m }]
        };

        var result = CartExitQueue.Find([oldUnit, newUnit], report, [report]);
        Assert.Contains(result.Choices, choice => choice.SessionItemIds.SequenceEqual([oldUnit.Id]));
        Assert.Contains(result.Choices, choice => choice.SessionItemIds.SequenceEqual([newUnit.Id]));
    }

    [Fact]
    public async Task ZeroPendingDistinctWeightDuplicateBarcodeExitRoutesToQueueInsteadOfCorruptingBill()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.Products.SingleAsync()).WeightTolerancePercent = 3m;
            var a = await db.ProductVariants.SingleAsync(v => v.Barcode == "A");
            a.WeightG = 100; a.PriceMinor = 1000;
            var b = await db.ProductVariants.SingleAsync(v => v.Barcode == "B");
            b.WeightG = 100; b.PriceMinor = 5000;
            await db.SaveChangesAsync();
        });

        // seq=1: Add A1 (100g, 1000) and B (100g, 5000).
        var first = await ReportAsync([Enter("A"), Enter("B")], new(0, 200, true));
        var a1Id = first.Session.Items.Single(i => i.Barcode == "A").Id;
        var bId = first.Session.Items.Single(i => i.Barcode == "B").Id;

        // Admin updates catalog weight & price for "A" to 200g / 2000.
        await _factory.InDatabaseAsync(async db =>
        {
            var a = await db.ProductVariants.SingleAsync(v => v.Barcode == "A");
            a.WeightG = 200; a.PriceMinor = 2000;
            await db.SaveChangesAsync();
        });

        // seq=2: Add A2 (200g, 2000). Cart now has 400g and Pending == 0.
        var second = await ReportAsync([Enter("A")], new(200, 400, true));
        var a2Id = second.Session.Items.Single(i => i.Barcode == "A" && i.Id != a1Id).Id;

        // seq=3: Remove A2 (200g) with Exit("A"). Must NOT eagerly remove A1 and auto-delete B!
        var exited = await ReportAsync([Exit("A")], new(400, 200, true));
        Assert.Equal(BasketState.Pending, exited.Session.BasketState);
        Assert.False(exited.Session.CanCheckout);
        Assert.Equal(3, exited.Session.Items.Count);
        Assert.Contains(exited.Session.ExitChoices, c => c.SessionItemIds.SequenceEqual([a2Id]));
        Assert.Contains(exited.Session.ExitChoices, c => c.SessionItemIds.OrderBy(x => x).SequenceEqual(new[] { a1Id, bId }.OrderBy(x => x)));

        // Customer confirms A2 was removed -> A1 (1000) + B (5000) = 6000 remain cleanly billed.
        var confirmed = await _cart.InvokeAsync<CartMovementResult>(
            "ConfirmExitChoice", _session, await ChoiceAsync(exited.Session.CurrentExitMovementId!.Value, [a2Id]));
        Assert.Equal(BasketState.Verified, confirmed.Session.BasketState);
        Assert.True(confirmed.Session.CanCheckout);
        Assert.Equal(6000, confirmed.Session.TotalMinor);
        Assert.Equal(new[] { a1Id, bId }.OrderBy(x => x), confirmed.Session.Items.Select(i => i.Id).OrderBy(x => x));
    }

    [Fact]
    public async Task SyntheticBlindExitExcludesSameMovementEnterUnitsPreventingSwapFraudAndPhantomAutoCancel()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.Products.SingleAsync()).WeightTolerancePercent = 3m;
            var a = await db.ProductVariants.SingleAsync(v => v.Barcode == "A");
            a.WeightG = 100; a.PriceMinor = 1000;
            var b = await db.ProductVariants.SingleAsync(v => v.Barcode == "B");
            b.WeightG = 100; b.PriceMinor = 5000;
            await db.SaveChangesAsync();
        });

        // Part A: Swap fraud (A=100g/1000 inside; Enter B=100g/5000 while unseen A exits -> actual=0).
        // B entered in seq=2 and MUST NOT be eligible for seq=2's synthetic blind exit -> A auto-removed, B billed!
        await ReportAsync([Enter("A")], new(0, 100, true));
        var swapped = await ReportAsync([Enter("B")], new(100, 100, true));
        Assert.Equal(BasketState.Verified, swapped.Session.BasketState);
        Assert.True(swapped.Session.CanCheckout);
        Assert.Equal(5000, swapped.Session.TotalMinor);
        Assert.Equal("B", Assert.Single(swapped.Session.Items).Barcode);

        // Part B: Phantom Enter C (300g) on non-empty cart (B=100g? use C=200g inside, phantom Enter A=100g with actual=0)
        // MUST NOT silently auto-cancel A -> enters NeedsStaff (NO_EXIT_MATCH)!
        await _factory.InDatabaseAsync(async db =>
        {
            var c = await db.ProductVariants.SingleAsync(v => v.Barcode == "C");
            c.WeightG = 300;
            await db.SaveChangesAsync();
        });
        await ReportAsync([Enter("C")], new(100, 400, true)); // Inside = [B(100g), C(300g)]
        var phantom = await ReportAsync([Enter("E")], new(400, 400, true)); // E=60g doesn't match B(100g) or C(300g)
        Assert.Equal(BasketState.NeedsStaff, phantom.Session.BasketState);
        Assert.Equal("NO_EXIT_MATCH", phantom.Session.StaffRequestReason);
        Assert.False(phantom.Session.CanCheckout);
    }

    [Fact]
    public async Task HonestZeroDeltaSwapWithinToleranceRemainsVerifiedAndOutOfToleranceSwapFails()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.Products.SingleAsync()).WeightTolerancePercent = 3m;
            (await db.ProductVariants.SingleAsync(v => v.Barcode == "B")).WeightG = 100;
            (await db.ProductVariants.SingleAsync(v => v.Barcode == "A")).WeightG = 102;
            (await db.ProductVariants.SingleAsync(v => v.Barcode == "C")).WeightG = 500;
            await db.SaveChangesAsync();
        });

        await ReportAsync([Enter("B")], new(0, 101, true));

        // Honest swap: Exit B (100g ± 3%, actual 101g) + Enter A (102g ± 3%, actual 101g) -> actual = 0 within [-5..+9].
        var swapped = await ReportAsync([Exit("B"), Enter("A")], new(101, 101, true));
        Assert.Equal(BasketState.Verified, swapped.Session.BasketState);
        Assert.True(swapped.Session.CanCheckout);
        Assert.Equal("A", Assert.Single(swapped.Session.Items).Barcode);

        // Out-of-tolerance zero-delta swap: Exit A (102g) + Enter C (500g) with actual = 0 must still fail!
        var impossible = await ReportAsync([Exit("A"), Enter("C")], new(101, 101, true));
        Assert.Equal(BasketState.NeedsStaff, impossible.Session.BasketState);
        Assert.Equal("MOVEMENT_WEIGHT_MISMATCH", impossible.Session.StaffRequestReason);
    }

    [Fact]
    public async Task OlderZeroPendingExitDoesNotLeakUncertaintyIntoLaterPendingAndChoiceReportsHeadroom()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.Products.SingleAsync()).WeightTolerancePercent = 3m;
            (await db.ProductVariants.SingleAsync(v => v.Barcode == "A")).WeightG = 1000;
            (await db.ProductVariants.SingleAsync(v => v.Barcode == "B")).WeightG = 1000;
            await db.SaveChangesAsync();
        });

        // Part A: A(1000g±3%, actual 1030g) + B(1000g±3%, actual 1000g), Pending=0.
        var entered = await ReportAsync([Enter("A"), Enter("B")], new(0, 2030, true));
        var aId = entered.Session.Items.Single(i => i.Barcode == "A").Id;

        // Blind exit of 1030g while ExitPending == 0±0 (ambiguous between A and B).
        var exit1 = await ReportAsync([], new(2030, 1000, true));
        Assert.Equal(BasketState.Pending, exit1.Session.BasketState);
        var exit1Id = exit1.Session.CurrentExitMovementId!.Value;

        // Later standalone unknown 50g enters (Pending = 50±0).
        await ReportAsync([], new(1000, 1050, true));

        // Confirm Exit1 = [A]: zero-Pending Exit1 must not leak package tolerance into later-added 50±0g Pending!
        var settled = await _cart.InvokeAsync<CartMovementResult>(
            "ConfirmExitChoice", _session, await ChoiceAsync(exit1Id, [aId]));
        Assert.Equal(BasketState.Pending, settled.Session.BasketState);
        Assert.Equal(50, settled.Session.PendingWeightG);
        Assert.Equal(0, settled.Session.PendingWeightUncertaintyG);

        // Part B: Choice builder & PendingPart report non-zero PendingWeightG when headroom lives in ExitPendingUncertaintyG.
        var report = new CartMovement
        {
            Id = Guid.NewGuid(), SessionId = _session, Sequence = 10, Status = CartMovementStatus.NeedsConfirmation,
            UnconfirmedExitWeightG = 30, ExitWeightUncertaintyG = 0,
            ExitPendingWeightG = 0, ExitPendingUncertaintyG = 30
        };
        Assert.Equal(30, CartExitQueue.PendingPart([], report));
        var (choices, _) = CartExitChoiceBuilder.Find([], weight: 30, pending: 0,
            exitWeightUncertainty: 0, pendingUncertainty: 30, requiredIds: [], allowedSelection: _ => true);
        var pendingOnlyChoice = Assert.Single(choices);
        Assert.Empty(pendingOnlyChoice.SessionItemIds);
        Assert.Equal(30, pendingOnlyChoice.PendingWeightG);
    }

    [Fact]
    public async Task BackwardClockClampsCheckConstraintTimestampsAndEmptyGuidsReturnValidationFailed()
    {
        // Part A: RemoveUnit clamps RemovedAt >= AddedAt even on backward clock skew.
        var addedAt = new DateTime(2026, 12, 3, 10, 0, 10, DateTimeKind.Utc);
        var unit = new SessionItem
        {
            Id = Guid.NewGuid(), SessionId = _session, VariantId = Guid.NewGuid(), Barcode = "A",
            UnitPriceMinor = 1000, ExpectedWeightG = 100, WeightTolerancePercent = 3m,
            BasketPresence = BasketPresence.Inside, AddedAt = addedAt
        };
        CartMovementProcessor.RemoveUnit(unit, addedAt.AddSeconds(-5));
        Assert.Equal(addedAt, unit.RemovedAt);

        // Part B: Empty PendingMovementId, empty AuditId, and FluentValidation errors all return 400 VALIDATION_FAILED.
        using var adminClient = _factory.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _factory.CreateToken("Admin"));

        var state = await SnapshotAsync();
        var badExitConfirm = await adminClient.PostAsJsonAsync($"/api/v1/sessions/{_session}/exit-confirmation",
            new ConfirmExitChoiceRequest(Guid.NewGuid(), Guid.NewGuid(), state.LastMovementSequence + 1, _boot, Guid.Empty, state.Version, []));
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, badExitConfirm.StatusCode);
        Assert.Contains("VALIDATION_FAILED", await badExitConfirm.Content.ReadAsStringAsync());

        var badAuditCommit = await adminClient.PostAsJsonAsync($"/api/v1/sessions/{_session}/audit/commit",
            new CartAuditCommand(Guid.NewGuid(), Guid.NewGuid(), state.LastMovementSequence + 1, _boot, state.Version) { AuditId = Guid.Empty });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, badAuditCommit.StatusCode);
        Assert.Contains("VALIDATION_FAILED", await badAuditCommit.Content.ReadAsStringAsync());

        var now = DateTime.UtcNow;
        var badMovement = await adminClient.PostAsJsonAsync($"/api/v1/sessions/{_session}/movements",
            new CartMovementRequest(Guid.NewGuid(), Guid.NewGuid(), Sequence: 0, _boot, now, now, [Enter("A")], new(0, 100, true)));
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, badMovement.StatusCode);
        Assert.Contains("VALIDATION_FAILED", await badMovement.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task SameMovementDifferentTrackEnterExitWithPendingDoesNotClearPendingOrBillDepartedUnit()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.Products.SingleAsync()).WeightTolerancePercent = 3m;
            var a = await db.ProductVariants.SingleAsync(v => v.Barcode == "A");
            a.WeightG = 100; a.PriceMinor = 500;
            await db.SaveChangesAsync();
        });

        // Seq 1: Unbilled expensive item X (97g) enters with no barcode -> Pending = 97g.
        await ReportAsync([Enter(null)], new(0, 97, true));

        // Seq 2: Dip cheap "A" (100g, 500 minor) in and out in one movement with different TrackIds (not exact TrackId match).
        // Must cancel as round-trip NoChange: Pending MUST stay 97g, "A" MUST NOT be billed, CanCheckout MUST stay false!
        var dipped = await ReportAsync([
            Enter("A") with { TrackId = "t1" },
            Exit("A") with { TrackId = "t2" }
        ], new(97, 97, true));

        Assert.Equal(BasketState.Pending, dipped.Session.BasketState);
        Assert.False(dipped.Session.CanCheckout);
        Assert.Empty(dipped.Session.Items);
        Assert.Equal(97, dipped.Session.PendingWeightG);
    }

    [Fact]
    public async Task SameMovementDifferentTrackEnterExitWhileExitQuestionOpenDoesNotTriggerNoExitMatch()
    {
        // Seq 1: A (100g) and D (100g) inside.
        var initial = await ReportAsync([Enter("A"), Enter("D")], new(0, 200, true));
        var aId = initial.Session.Items.Single(i => i.Barcode == "A").Id;

        // Seq 2: Blind 100g exit opens Q1 (ambiguous between A and D).
        var q1 = await ReportAsync([], new(200, 100, true));
        Assert.Equal(BasketState.Pending, q1.Session.BasketState);

        // Seq 3: Honest shopper dips B (200g) in and out in one movement with differing/null TrackId while Q1 is open.
        await ReportAsync([
            Enter("B") with { TrackId = "t1" },
            Exit("B") with { TrackId = "t2" }
        ], new(100, 100, true));

        // Seq 4: Confirm Q1 = [A] -> must resolve cleanly to Verified with only D remaining (no false NO_EXIT_MATCH!).
        var settled = await _cart.InvokeAsync<CartMovementResult>(
            "ConfirmExitChoice", _session, await ChoiceAsync(q1.Session.CurrentExitMovementId!.Value, [aId]));
        Assert.Equal(BasketState.Verified, settled.Session.BasketState);
        Assert.True(settled.Session.CanCheckout);
        Assert.Equal("D", Assert.Single(settled.Session.Items).Barcode);
    }

    [Fact]
    public async Task TrackedRoundTripCombinedWithIdentifiedExitDoesNotThrowNullReferenceException()
    {
        await ReportAsync([Enter("A")], new(0, 100, true));

        // Same-movement tracked round-trip of B ("t1") alongside an identified Exit of A ("t2").
        var result = await ReportAsync([
            Enter("B") with { CameraId = "c1", TrackId = "t1" },
            Exit("B") with { CameraId = "c1", TrackId = "t1" },
            Exit("A") with { CameraId = "c1", TrackId = "t2" }
        ], new(100, 0, true));

        Assert.Equal(BasketState.Verified, result.Session.BasketState);
        Assert.True(result.Session.CanCheckout);
        Assert.Empty(result.Session.Items);
        Assert.Equal(0, result.Session.TotalMinor);
    }

    [Fact]
    public async Task SameSkuSwapBetweenScannedWaitingUnitAndInsideUnitDoesNotDoubleBill()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.Products.SingleAsync()).WeightTolerancePercent = 3m;
            await db.SaveChangesAsync();
        });

        // Seq 1: Place unit1 ("A", 100g, 1000 minor) with TrackId="t1".
        var first = await ReportAsync([Enter("A") with { CameraId = "c1", TrackId = "t1" }], new(0, 100, true));
        var unit1Id = Assert.Single(first.Session.Items).Id;

        // Seq 2: Scan replacement unit2 ("A") -> enters waiting as Unconfirmed.
        var scanned = await ReportAsync([Scan("A")], weight: null);
        Assert.Equal(2, scanned.Session.Items.Count);
        var unit2Id = scanned.Session.Items.Single(i => i.Id != unit1Id).Id;

        // Seq 3: Place unit2 ("t2") and remove unit1 ("t1") in one movement -> must confirm unit2 and remove unit1 (no 2x charge!).
        var swapped = await ReportAsync([
            Enter("A") with { CameraId = "c1", TrackId = "t2" },
            Exit("A") with { CameraId = "c1", TrackId = "t1" }
        ], new(100, 100, true));

        Assert.Equal(BasketState.Verified, swapped.Session.BasketState);
        Assert.True(swapped.Session.CanCheckout);
        Assert.Equal(1000, swapped.Session.TotalMinor);
        var remaining = Assert.Single(swapped.Session.Items);
        Assert.Equal(unit2Id, remaining.Id);
        Assert.Equal(BasketPresence.Inside, remaining.BasketPresence);
    }

    [Fact]
    public async Task RefreshBasketStateOverweightGuardMarksDecisionNeedsConfirmationInPendingMovements()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.Products.SingleAsync()).WeightTolerancePercent = 3m;
            await db.SaveChangesAsync();
        });

        // Seq 1: Known Enter MILK (1000g ± 3% -> [970..1030], actual 1030g).
        await ReportAsync([Enter("MILK")], new(0, 1030, true));

        // Seq 2: Known Exit MILK with hidden 60g sneak-in (1030 -> 60, actual -970 fits [-1030..-970]).
        // Overweight guard catches observed 60g > 0g and MUST mark decision NeedsConfirmation so PendingMovements is non-empty!
        var caught = await ReportAsync([Exit("MILK")], new(1030, 60, true));
        Assert.Equal(BasketState.Pending, caught.Session.BasketState);
        Assert.False(caught.Session.CanCheckout);
        Assert.Equal(60, caught.Session.PendingWeightG);
        Assert.Equal(0, caught.Session.PendingWeightUncertaintyG);
        Assert.Equal("NeedsConfirmation", caught.Movement.Status);
        var pendingMovement = Assert.Single(caught.Session.PendingMovements);
        Assert.Equal(caught.Movement.MovementId, pendingMovement.MovementId);
        Assert.Equal("UNIDENTIFIED_WEIGHT", pendingMovement.ReasonCode);
    }

    [Fact]
    public async Task PositiveResidualPendingAdditionPreservesTightLowerBoundWhenPendingLessThanUncertainty()
    {
        await _factory.InDatabaseAsync(async db =>
        {
            (await db.Products.SingleAsync()).WeightTolerancePercent = 3m;
            await db.SaveChangesAsync();
        });

        // Seq 1: Known MILK (1000g ± 3%, actual 970g) + unknown U1 (40g) -> actual = 1010 -> Pending = 10 ± 30g ([0, 40]).
        var first = await ReportAsync([Enter("MILK"), Enter(null)], new(0, 1010, true));
        Assert.Equal(10, first.Session.PendingWeightG);
        Assert.Equal(30, first.Session.PendingWeightUncertaintyG);

        // Seq 2: Standalone unknown U2 (50g, 0 uncertainty) -> true interval [0+50, 40+50] = [50, 90] -> 70 ± 20g!
        var second = await ReportAsync([Enter(null)], new(1010, 1060, true));
        Assert.Equal(70, second.Session.PendingWeightG);
        Assert.Equal(20, second.Session.PendingWeightUncertaintyG);
    }

    private async Task<CartMovementRequest> RequestAsync(IReadOnlyList<CartMovementItemRequest> items, BasketWeightDto? weight = null)
    {
        var state = await SnapshotAsync();
        var now = DateTime.UtcNow;
        return new(Guid.NewGuid(), Guid.NewGuid(), state.LastMovementSequence + 1, _boot, now, now, items, weight);
    }

    private async Task<CartMovementResult> ReportAsync(IReadOnlyList<CartMovementItemRequest> items, BasketWeightDto? weight = null)
        => await SendAsync(await RequestAsync(items, weight));

    private Task<CartMovementResult> SendAsync(CartMovementRequest request)
        => _cart.InvokeAsync<CartMovementResult>("ReportCartMovement", _session, request);

    private Task<CartSummaryResponse> SnapshotAsync()
        => _cart.InvokeAsync<CartSummaryResponse>("JoinCartGroup", CartId, Token);

    private async Task<ConfirmExitChoiceRequest> ChoiceAsync(Guid movement, IReadOnlyList<Guid> ids)
    {
        var state = await SnapshotAsync();
        return new(Guid.NewGuid(), Guid.NewGuid(), state.LastMovementSequence + 1, _boot, movement, state.Version, ids);
    }

    private async Task<HubConnection> ConnectAsync(bool admin = false)
    {
        var accessToken = admin ? _factory.CreateToken() : null;
        var connection = new HubConnectionBuilder().WithUrl("http://localhost/hubs/cart", options =>
        {
            options.Transports = HttpTransportType.LongPolling;
            options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
            if (accessToken is not null) options.AccessTokenProvider = () => Task.FromResult<string?>(accessToken);
        }).Build();
        await connection.StartAsync();
        if (!admin) await connection.InvokeAsync<CartSummaryResponse?>("JoinCartGroup", CartId, Token);
        return connection;
    }

    private static CartMovementItemRequest Scan(string barcode) => new(CartItemAction.Scan, barcode, CartItemSource.Scanner);
    private static CartMovementItemRequest Enter(string? barcode) => new(CartItemAction.Enter, barcode, Confidence: 0.95f);
    private static CartMovementItemRequest Exit(string? barcode) => new(CartItemAction.Exit, barcode, Confidence: 0.95f);
}
