import 'package:flutter_test/flutter_test.dart';
import 'package:sare_kiosk/features/session/data/models/session_models.dart';

void main() {
  group('SessionModels — backend DTO & enum parity', () {
    test('parses CartSummaryResponse with .NET Ticks, numeric enums, exitChoices, and activePayment', () {
      final json = <String, dynamic>{
        'sessionId': '11111111-1111-1111-1111-111111111111',
        'cartId': 'CART-01',
        'userId': '22222222-2222-2222-2222-222222222222',
        'userName': 'Ahmed',
        'status': 'open',
        'totalMinor': 13000,
        'itemsCount': 2,
        'startedAt': '2026-12-01T10:00:00Z',
        'updatedAt': '2026-12-01T10:05:00Z',
        'version': '639001803000000000',
        'lastMovementSequence': 4,
        'basketWeightG': 360,
        'expectedBasketWeightG': 360,
        'pendingWeightG': 180,
        'pendingWeightUncertaintyG': 6,
        'basketState': 1, // Pending
        'currentExitMovementId': '33333333-3333-3333-3333-333333333333',
        'unconfirmedExitWeightG': 180,
        'canCheckout': false,
        'items': [
          {
            'id': 'item-1',
            'variantId': 'var-1',
            'productId': 'prod-1',
            'barcode': '6223000123456',
            'nameAr': 'تونا',
            'nameEn': 'Tuna',
            'unitPriceMinor': 6500,
            'expectedWeightG': 180,
            'source': 1, // Scanner
            'addedAt': '2026-12-01T10:01:00Z',
            'basketPresence': 1, // Inside
            'removalRequestedAt': '2026-12-01T10:04:00Z',
            'weightTolerancePercent': 3.0,
          },
          {
            'id': 'item-2',
            'variantId': 'var-1',
            'productId': 'prod-1',
            'barcode': '6223000123456',
            'nameAr': 'تونا',
            'nameEn': 'Tuna',
            'unitPriceMinor': 6500,
            'expectedWeightG': 180,
            'source': 0, // Vision
            'addedAt': '2026-12-01T10:02:00Z',
            'basketPresence': 1,
            'weightTolerancePercent': 3.0,
          },
        ],
        'exitChoices': [
          {
            'sessionItemIds': ['item-1'],
            'invoiceWeightG': 180,
            'pendingWeightG': 0,
          },
        ],
        'activePayment': {
          'paymentId': 'pay-1',
          'paymentMethodCode': 'mock_qr',
          'providerKey': 'mock_qr',
          'amountMinor': 13000,
          'currency': 'EGP',
          'status': 0, // Pending
          'referenceCode': 'SARE-123456',
          'actionType': 1, // QrUrl
          'actionPayload': 'https://pay.sare.local/qr/1',
          'createdAtUtc': '2026-12-01T10:05:00Z',
        },
      };

      final summary = SessionSummary.fromJson(json);

      expect(summary.version, '639001803000000000');
      expect(
        SessionSummary.isNewerVersion(
          '639001803000000001',
          summary.version,
        ),
        isTrue,
      );
      expect(
        SessionSummary.isNewerVersion(
          '639001803000000000',
          summary.version,
        ),
        isFalse,
      );
      expect(summary.basketState, BasketStateX.pending);
      expect(summary.canCheckout, isFalse);
      expect(summary.lastMovementSequence, 4);
      expect(summary.basketWeightG, 360);
      expect(summary.pendingWeightG, 180);
      expect(summary.exitChoices, hasLength(1));
      expect(summary.currentExitMovementId,
          '33333333-3333-3333-3333-333333333333');
      expect(summary.activePayment?.actionType, PaymentActionTypeX.qrUrl);
      expect(summary.activePayment?.referenceCode, 'SARE-123456');

      // Coalesced item retains unit-level removalRequestedAt tracking
      expect(summary.items, hasLength(1));
      final coalesced = summary.items.single;
      expect(coalesced.quantity, 2);
      expect(coalesced.mergedIds, ['item-1', 'item-2']);
      expect(coalesced.pendingRemovalIds, ['item-1']);
      expect(coalesced.nonPendingIds, ['item-2']);
      expect(coalesced.pendingRemovalCount, 1);
      expect(coalesced.hasPendingRemoval, isTrue);
      expect(coalesced.allPendingRemoval, isFalse);

      // Lossless JSON snapshot roundtrip
      final roundtrip = SessionSummary.fromJson(summary.toJson());
      expect(roundtrip.items.single.mergedIds, ['item-1', 'item-2']);
      expect(roundtrip.items.single.pendingRemovalIds, ['item-1']);
      expect(roundtrip.version, summary.version);
    });

    test('handles nullable expectedWeightG for Scan-only unconfirmed items', () {
      final summary = SessionSummary.fromJson(const {
        'sessionId': 's1',
        'cartId': 'CART-01',
        'status': 'open',
        'totalMinor': 6500,
        'itemsCount': 1,
        'startedAt': '2026-12-01T10:00:00Z',
        'updatedAt': '2026-12-01T10:00:00Z',
        'items': [
          {
            'id': 'u1',
            'variantId': 'v1',
            'productId': 'p1',
            'barcode': '6223000123456',
            'nameAr': 'تونا',
            'nameEn': 'Tuna',
            'unitPriceMinor': 6500,
            'expectedWeightG': null,
            'source': 1,
            'basketPresence': 0, // Unconfirmed
            'addedAt': '2026-12-01T10:00:00Z',
          }
        ],
      });

      expect(summary.items.single.expectedWeightG, isNull);
      expect(summary.items.single.basketPresence, BasketPresenceX.unconfirmed);
      expect(summary.items.single.source, CartItemSourceX.scanner);
    });
  });
}
