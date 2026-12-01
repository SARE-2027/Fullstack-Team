import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:sare_kiosk/core/utils/money.dart';
import 'package:sare_kiosk/features/cart/data/repositories/local_smart_cart_engine.dart';
import 'package:sare_kiosk/features/session/data/models/session_models.dart';

void main() {
  group('Money.splitVat — exact integer arithmetic', () {
    test('subtotal + vat always equals totalMinor across edge values', () {
      for (final total in [0, 1, 50, 100, 114, 1500, 6500, 12345, 99999]) {
        final res = Money.splitVat(total);
        expect(res.subtotalMinor + res.vatMinor, total);
        expect(res.subtotalMinor, greaterThanOrEqualTo(0));
        expect(res.vatMinor, greaterThanOrEqualTo(0));
      }
      // Exact 114 minor (1.14 EGP): subtotal = 100, vat = 14
      final exact = Money.splitVat(114);
      expect(exact.subtotalMinor, 100);
      expect(exact.vatMinor, 14);

      // 11400 minor (114.00 EGP): subtotal = 10000, vat = 1400
      final exactHundred = Money.splitVat(11400);
      expect(exactHundred.subtotalMinor, 10000);
      expect(exactHundred.vatMinor, 1400);
    });
  });

  group('LocalSmartCartEngine — 3% CartWeightPolicy parity', () {
    test('weightRangeFor mirrors CartWeightRange.For ceiling math', () {
      // 180g Tuna: 3% = 5.4 -> ceil 6g -> [174, 186]
      final tuna = LocalSmartCartEngine.weightRangeFor(180);
      expect(tuna.allowance, 6);
      expect(tuna.min, 174);
      expect(tuna.max, 186);

      // 1050g Juice: 3% = 31.5 -> ceil 32g -> [1018, 1082]
      final juice = LocalSmartCartEngine.weightRangeFor(1050);
      expect(juice.allowance, 32);
      expect(juice.min, 1018);
      expect(juice.max, 1082);

      // 65g Chips: 3% = 1.95 -> ceil 2g -> [63, 67]
      final chips = LocalSmartCartEngine.weightRangeFor(65);
      expect(chips.allowance, 2);
      expect(chips.min, 63);
      expect(chips.max, 67);
    });

    test('accepts 1050g juice at +20g (within 3%) and rejects 65g chips at +5g', () {
      final engine = LocalSmartCartEngine();
      final session = engine.startSession(cartId: 'CART-01');

      // 1050 + 20 = 1070g (within ±32g) -> accepted
      final okJuice = engine.processItemDetection(
        sessionId: session.sessionId,
        barcode: '6223000654321',
        measuredWeightG: 1070,
      );
      expect(okJuice.success, isTrue);
      expect(okJuice.isWeightMismatch, isFalse);

      // 65 + 5 = 70g (exceeds ±2g) -> rejected
      final badChips = engine.processItemDetection(
        sessionId: session.sessionId,
        barcode: '6223000555666',
        measuredWeightG: 70,
      );
      expect(badChips.success, isFalse);
      expect(badChips.isWeightMismatch, isTrue);
    });

    test('supports custom per-SKU weight tolerance override', () {
      const custom = KioskCatalogProduct(
        productId: 'p1',
        variantId: 'v1',
        barcode: '111',
        nameAr: 'منتج',
        nameEn: 'Product',
        categoryAr: 'فئة',
        categoryEn: 'Cat',
        priceMinor: 1000,
        weightG: 100,
        icon: Icons.shopping_bag,
        weightTolerancePercent: 10.0,
      );
      final range = LocalSmartCartEngine.weightRangeFor(
        custom.weightG,
        custom.effectiveTolerancePercent,
      );
      expect(range.allowance, 10);
      expect(range.min, 90);
      expect(range.max, 110);
    });

    test('!isScaleReady records item as unconfirmed without weight rejection', () {
      final engine = LocalSmartCartEngine();
      final session = engine.startSession(cartId: 'CART-01');

      final res = engine.processItemDetection(
        sessionId: session.sessionId,
        barcode: '6223000123456',
        isScaleReady: false,
      );
      expect(res.success, isTrue);
      expect(res.session!.items.single.basketPresence,
          BasketPresenceX.unconfirmed);
      expect(res.session!.lastMovementSequence, 1);
    });
  });
}
