import 'dart:convert';

import 'package:flutter_test/flutter_test.dart';
import 'package:http/http.dart' as http;
import 'package:http/testing.dart';
import 'package:sare_kiosk/core/api/api_client.dart';
import 'package:sare_kiosk/core/api/cart_hub_client.dart';
import 'package:sare_kiosk/core/config/kiosk_config_exports.dart';
import 'package:sare_kiosk/core/storage/session_store.dart';
import 'package:sare_kiosk/features/cart/data/repositories/cart_repository.dart';
import 'package:sare_kiosk/features/cart/data/repositories/local_smart_cart_engine.dart';
import 'package:sare_kiosk/features/session/data/models/session_models.dart';
import 'package:sare_kiosk/features/session/data/repositories/session_repository.dart';
import 'package:shared_preferences/shared_preferences.dart';

import 'cart_hub_client_test.dart';

Map<String, dynamic> _sampleSessionJson({
  required String sessionId,
  String cartId = 'CART-01',
  String? userId,
  String? userName,
  String status = 'open',
  String version = '639001800000000000',
  int basketState = 0,
  bool canCheckout = true,
  List<Map<String, dynamic>> items = const [],
}) {
  return {
    'sessionId': sessionId,
    'cartId': cartId,
    'userId': ?userId,
    'userName': ?userName,
    'status': status,
    'totalMinor': items.fold<int>(
      0,
      (sum, i) => sum + ((i['unitPriceMinor'] as int?) ?? 0),
    ),
    'itemsCount': items.length,
    'startedAt': '2026-12-01T10:00:00Z',
    'updatedAt': '2026-12-01T10:01:00Z',
    'version': version,
    'lastMovementSequence': 1,
    'basketState': basketState,
    'canCheckout': canCheckout,
    'items': items,
  };
}

Map<String, dynamic> _samplePaymentTxJson({
  String id = 'pay-1',
  String sessionId = 'sess-1',
  String method = 'instapay',
  int status = 0,
  int actionType = 3,
}) {
  return {
    'id': id,
    'purpose': 0,
    'sessionId': sessionId,
    'paymentMethodCode': method,
    'providerKey': method,
    'amountMinor': 6500,
    'currency': 'EGP',
    'status': status,
    'idempotencyKey': 'idem-1',
    'referenceCode': 'SARE-102030',
    'actionType': actionType,
    'actionPayload': 'instapay://sare@store',
    'createdAtUtc': '2026-12-01T10:01:00Z',
  };
}

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();

  setUp(() {
    SharedPreferences.setMockInitialValues({});
  });

  group('ApiClient /api/v1 cross-stack HTTP contracts', () {
    test('calls /api/v1/variants/by-barcode, /api/v1/payment-methods, telemetry PATCH, and mock endpoints', () async {
      final recorded = <(String method, Uri url, Map<String, String> headers, String body)>[];

      final api = ApiClient(
        baseUrl: 'http://localhost:5000',
        httpClient: MockClient((req) async {
          recorded.add((req.method, req.url, req.headers, req.body));
          final path = req.url.path;

          if (path == '/api/v1/variants/by-barcode/6223000123456') {
            return http.Response(
              jsonEncode({
                'id': 'var-1',
                'productId': 'prod-1',
                'categoryId': 'cat-1',
                'productNameAr': 'تونا',
                'productNameEn': 'Tuna',
                'barcode': '6223000123456',
                'priceMinor': 6500,
                'weightG': 180,
                'optionValueIds': <String>[],
                'options': <Object>[],
              }),
              200,
              headers: {'content-type': 'application/json; charset=utf-8'},
            );
          }

          if (path == '/api/v1/payment-methods' &&
              req.url.queryParameters['channel'] == 'kiosk') {
            return http.Response(
              jsonEncode({
                'currency': 'EGP',
                'walletBalanceMinor': null,
                'methods': [
                  {
                    'code': 'cash',
                    'providerKey': 'cash',
                    'nameAr': 'كاشير',
                    'nameEn': 'Cashier',
                    'sortOrder': 2,
                    'requiresAuthenticatedUser': false,
                    'supportsKiosk': true,
                    'supportsMobile': false,
                    'supportsWalletTopUp': false,
                    'supportsTransferProof': false,
                    'isAsynchronous': true,
                    'expiresInSeconds': 900,
                    'isEligibleForCurrentContext': true,
                  },
                  {
                    'code': 'mock_qr',
                    'providerKey': 'mock_qr',
                    'nameAr': 'QR تجريبي',
                    'nameEn': 'Mock QR',
                    'sortOrder': 1,
                    'requiresAuthenticatedUser': false,
                    'supportsKiosk': true,
                    'supportsMobile': true,
                    'supportsWalletTopUp': false,
                    'supportsTransferProof': false,
                    'isAsynchronous': true,
                    'expiresInSeconds': 900,
                    'isEligibleForCurrentContext': true,
                  },
                ],
              }),
              200,
              headers: {'content-type': 'application/json; charset=utf-8'},
            );
          }

          if (path == '/api/v1/carts/CART-01/telemetry') {
            return http.Response(
              jsonEncode({
                'cartId': 'CART-01',
                'status': 'active',
                'batteryPct': 84,
                'nextReportIntervalSeconds': 60,
                'acknowledgedAt': '2026-12-01T10:02:00Z',
              }),
              200,
            );
          }

          if (path == '/api/v1/payments/mock/pay-99/complete') {
            return http.Response(
              jsonEncode(_samplePaymentTxJson(
                id: 'pay-99',
                method: 'mock_qr',
                status: 1,
                actionType: 1,
              )),
              200,
            );
          }

          if (path == '/api/v1/payments/mock/pay-99/fail') {
            return http.Response(
              jsonEncode(_samplePaymentTxJson(
                id: 'pay-99',
                method: 'mock_qr',
                status: 2,
                actionType: 1,
              )),
              200,
            );
          }

          return http.Response('{"message":"not found"}', 404);
        }),
      );
      addTearDown(api.close);

      final variant = await api.getVariantByBarcode(' 6223000123456 ');
      expect(variant, isNotNull);
      expect(variant!.id, 'var-1');
      expect(variant.priceMinor, 6500);
      expect(variant.weightG, 180);

      final methods = await api.getPaymentMethods(channel: 'kiosk');
      expect(methods, isNotNull);
      expect(methods!.currency, 'EGP');
      expect(methods.methods.map((m) => m.code).toList(), ['mock_qr', 'cash']);

      final telemetry = await api.updateCartTelemetry(
        cartId: 'CART-01',
        cartToken: 'dev-secret',
        batteryPct: 84,
        swVersion: '1.0.0',
        status: 0,
      );
      expect(telemetry?.batteryPct, 84);
      expect(telemetry?.nextReportIntervalSeconds, 60);
      final patchReq = recorded.firstWhere(
        (r) => r.$1 == 'PATCH' && r.$2.path == '/api/v1/carts/CART-01/telemetry',
      );
      expect(patchReq.$3['X-Cart-Token'], 'dev-secret');

      final mockOk = await api.simulateMockPayment(paymentId: 'pay-99', succeed: true);
      expect(mockOk?.status, PaymentStatusX.succeeded);

      final mockFail = await api.simulateMockPayment(paymentId: 'pay-99', succeed: false);
      expect(mockFail?.status, PaymentStatusX.failed);
    });
  });

  group('CartHub & Repository cross-stack command contracts', () {
    test('ConfirmExitChoice, RequestStaff, SubmitTransferProof, CancelPayment, AttachCustomer, CreateSessionClaimCode', () async {
      final hubCalls = <(String target, List<dynamic> args)>[];

      final hub = CartHubClient(
        baseUrl: 'http://localhost:5000',
        autoReconnect: false,
        transportFactory: (uri) async => FakeCartHubTransport()
          ..onClientFrame = (raw, self) {
            final map = jsonDecode(raw) as Map<String, dynamic>;
            if (map['protocol'] == 'json') {
              self.pushFrame({});
              return;
            }
            if (map['type'] != 1) return;
            final target = map['target'] as String;
            final args = map['arguments'] as List;
            hubCalls.add((target, args));

            if (target == 'JoinCartGroup') {
              self.pushFrame({'type': 3, 'invocationId': map['invocationId'], 'result': null});
            } else if (target == 'UpdateCartTelemetry') {
              self.pushFrame({
                'type': 3,
                'invocationId': map['invocationId'],
                'result': {
                  'cartId': 'CART-01',
                  'status': 'active',
                  'nextReportIntervalSeconds': 60,
                  'acknowledgedAt': '2026-12-01T10:00:00Z',
                },
              });
            } else if (target == 'ConfirmExitChoice') {
              final req = args[1] as Map<String, dynamic>;
              self.pushFrame({
                'type': 3,
                'invocationId': map['invocationId'],
                'result': {
                  'eventId': req['eventId'],
                  'nextSequence': (req['sequence'] as int) + 1,
                  'movement': {
                    'movementId': req['movementId'],
                    'status': 'Accepted',
                    'items': <Object>[],
                  },
                  'session': _sampleSessionJson(
                    sessionId: args[0] as String,
                    version: '639001800000000001',
                    basketState: 0,
                    canCheckout: true,
                  ),
                },
              });
            } else if (target == 'RequestStaff') {
              final req = args[1] as Map<String, dynamic>;
              self.pushFrame({
                'type': 3,
                'invocationId': map['invocationId'],
                'result': {
                  'eventId': req['eventId'],
                  'nextSequence': (req['sequence'] as int) + 1,
                  'movement': {
                    'movementId': req['movementId'],
                    'status': 'NeedsConfirmation',
                    'items': <Object>[],
                  },
                  'session': _sampleSessionJson(
                    sessionId: args[0] as String,
                    version: '639001800000000002',
                    basketState: 2,
                    canCheckout: false,
                  ),
                },
              });
            } else if (target == 'SubmitTransferProof') {
              self.pushFrame({
                'type': 3,
                'invocationId': map['invocationId'],
                'result': _samplePaymentTxJson(
                  id: args[1] as String,
                  sessionId: args[0] as String,
                  status: 0,
                ),
              });
            } else if (target == 'CancelPayment') {
              self.pushFrame({
                'type': 3,
                'invocationId': map['invocationId'],
                'result': _samplePaymentTxJson(
                  id: args[1] as String,
                  sessionId: args[0] as String,
                  status: 3, // Cancelled
                ),
              });
            } else if (target == 'AttachCustomer') {
              self.pushFrame({
                'type': 3,
                'invocationId': map['invocationId'],
                'result': _sampleSessionJson(
                  sessionId: args[0] as String,
                  userId: 'cust-1',
                  userName: 'Omar Khaled',
                ),
              });
            } else if (target == 'CreateSessionClaimCode') {
              self.pushFrame({
                'type': 3,
                'invocationId': map['invocationId'],
                'result': {
                  'sessionId': args[0],
                  'cartId': 'CART-01',
                  'claimCode': 'SARE-CLAIM-42',
                  'expiresAtUtc': '2026-12-01T10:10:00Z',
                },
              });
            }
          },
      );
      addTearDown(hub.dispose);

      await hub.ensureConnectedAndJoined(
        cartId: 'CART-01',
        configuredHardwareToken: 'dev-token',
      );

      final api = ApiClient(
        baseUrl: 'http://localhost:5000',
        httpClient: MockClient((_) async => http.Response('{}', 200)),
      );
      addTearDown(api.close);

      final engine = LocalSmartCartEngine();
      final store = SessionStore();
      const cfg = KioskConfig(hardwareToken: 'dev-token');
      engine.cacheSession(SessionSummary.fromJson(_sampleSessionJson(
        sessionId: 'sess-1',
        basketState: 1,
        canCheckout: false,
      )));

      final cartRepo = CartRepository(api, engine, hub, cfg, store);
      final sessionRepo = SessionRepository(api, engine, hub, cfg, store);

      // 1. ConfirmExitChoice
      final exitRes = await cartRepo.confirmExitChoice(
        sessionId: 'sess-1',
        pendingMovementId: 'pend-mov-1',
        expectedVersion: '639001800000000000',
        sessionItemIds: ['item-1'],
        needsStaff: false,
      );
      expect(exitRes.isRight, isTrue);
      final exitCall = hubCalls.last;
      expect(exitCall.$1, 'ConfirmExitChoice');
      expect(exitCall.$2[0], 'sess-1');
      final exitPayload = exitCall.$2[1] as Map<String, dynamic>;
      expect(exitPayload['pendingMovementId'], 'pend-mov-1');
      expect(exitPayload['expectedVersion'], '639001800000000000');
      expect(exitPayload['sessionItemIds'], ['item-1']);
      expect(exitPayload['needsStaff'], isFalse);

      // 2. RequestStaff
      final staffRes = await cartRepo.requestStaff(
        sessionId: 'sess-1',
        reason: 'CUSTOMER_REQUESTED_HELP',
      );
      expect(staffRes.isRight, isTrue);
      expect(staffRes.rightOrNull!.basketState, BasketStateX.needsStaff);
      expect(hubCalls.last.$1, 'RequestStaff');
      final staffPayload = hubCalls.last.$2[1] as Map<String, dynamic>;
      expect(staffPayload['reason'], 'CUSTOMER_REQUESTED_HELP');

      // 3. SubmitTransferProof
      final proofRes = await cartRepo.submitTransferProof(
        sessionId: 'sess-1',
        paymentId: 'pay-1',
        senderIdentifier: '01012345678',
        senderReference: 'REF-777',
      );
      expect(proofRes.isRight, isTrue);
      expect(hubCalls.last.$1, 'SubmitTransferProof');
      expect(hubCalls.last.$2[0], 'sess-1');
      expect(hubCalls.last.$2[1], 'pay-1');
      expect(hubCalls.last.$2[2], {
        'senderIdentifier': '01012345678',
        'senderReference': 'REF-777',
      });

      // 4. CancelPayment
      final cancelRes = await cartRepo.cancelPayment(
        sessionId: 'sess-1',
        paymentId: 'pay-1',
      );
      expect(cancelRes.isRight, isTrue);
      expect(cancelRes.rightOrNull!.status, PaymentStatusX.cancelled);
      expect(hubCalls.last.$1, 'CancelPayment');
      expect(hubCalls.last.$2, ['sess-1', 'pay-1']);

      // 5. AttachCustomer (trims NFC UID)
      final attachRes = await sessionRepo.attachCustomer('sess-1', '  NFC-TEST  ');
      expect(attachRes.isRight, isTrue);
      expect(attachRes.rightOrNull!.userName, 'Omar Khaled');
      expect(hubCalls.last.$1, 'AttachCustomer');
      expect(hubCalls.last.$2, ['sess-1', 'NFC-TEST']);

      // 6. CreateSessionClaimCode
      final claimRes = await sessionRepo.createSessionClaimCode('sess-1');
      expect(claimRes.isRight, isTrue);
      expect(claimRes.rightOrNull!.claimCode, 'SARE-CLAIM-42');
      expect(hubCalls.last.$1, 'CreateSessionClaimCode');
      expect(hubCalls.last.$2, ['sess-1']);

      // 7. BigInt .NET Ticks precision beyond 2^53
      expect(
        SessionSummary.isNewerVersion('639001800000000002', '639001800000000001'),
        isTrue,
      );
    });

    test('SessionRepository.startSession closes mismatched existing cart session before starting new one', () async {
      final sequence = <String>[];

      final hub = CartHubClient(
        baseUrl: 'http://localhost:5000',
        autoReconnect: false,
        transportFactory: (uri) async => FakeCartHubTransport()
          ..onClientFrame = (raw, self) {
            final map = jsonDecode(raw) as Map<String, dynamic>;
            if (map['protocol'] == 'json') {
              self.pushFrame({});
              return;
            }
            if (map['type'] != 1) return;
            final target = map['target'] as String;
            sequence.add(target);

            if (target == 'JoinCartGroup') {
              // Return an existing open guest session with 1 item
              self.pushFrame({
                'type': 3,
                'invocationId': map['invocationId'],
                'result': _sampleSessionJson(
                  sessionId: 'stale-sess',
                  items: [
                    {
                      'id': 'u1',
                      'variantId': 'v1',
                      'productId': 'p1',
                      'barcode': '6223000123456',
                      'nameAr': 'تونا',
                      'nameEn': 'Tuna',
                      'unitPriceMinor': 6500,
                      'expectedWeightG': 180,
                      'source': 1,
                      'basketPresence': 1,
                      'addedAt': '2026-12-01T10:00:00Z',
                    },
                  ],
                ),
              });
            } else if (target == 'UpdateCartTelemetry') {
              self.pushFrame({
                'type': 3,
                'invocationId': map['invocationId'],
                'result': {
                  'cartId': 'CART-01',
                  'status': 'active',
                  'nextReportIntervalSeconds': 60,
                  'acknowledgedAt': '2026-12-01T10:00:00Z',
                },
              });
            } else if (target == 'CloseSession') {
              self.pushFrame({
                'type': 3,
                'invocationId': map['invocationId'],
                'result': _sampleSessionJson(
                  sessionId: 'stale-sess',
                  status: 'closed',
                  canCheckout: false,
                ),
              });
            } else if (target == 'StartSession') {
              self.pushFrame({
                'type': 3,
                'invocationId': map['invocationId'],
                'result': _sampleSessionJson(
                  sessionId: 'fresh-sess',
                  userId: 'cust-1',
                  userName: 'Omar Khaled',
                ),
              });
            }
          },
      );
      addTearDown(hub.dispose);

      final api = ApiClient(
        baseUrl: 'http://localhost:5000',
        httpClient: MockClient((_) async => http.Response('{}', 200)),
      );
      addTearDown(api.close);

      final repo = SessionRepository(
        api,
        LocalSmartCartEngine(),
        hub,
        const KioskConfig(hardwareToken: 'dev-token'),
        SessionStore(),
      );

      final res = await repo.startSession(cartId: 'CART-01', nfcUid: 'NFC-TEST');
      expect(res.isRight, isTrue);
      expect(res.rightOrNull!.sessionId, 'fresh-sess');
      expect(sequence.where((s) => s != 'UpdateCartTelemetry').toList(), [
        'JoinCartGroup',
        'CloseSession',
        'StartSession',
      ]);
    });
  });
}
