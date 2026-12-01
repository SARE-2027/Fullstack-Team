import 'dart:async';
import 'dart:convert';

import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:http/http.dart' as http;
import 'package:http/testing.dart';
import 'package:sare_kiosk/core/api/api_client.dart';
import 'package:sare_kiosk/core/api/cart_hub_client.dart';
import 'package:sare_kiosk/core/bloc/locale_cubit.dart';
import 'package:sare_kiosk/core/bloc/theme_cubit.dart';
import 'package:sare_kiosk/core/config/kiosk_config_exports.dart';
import 'package:sare_kiosk/core/routing/app_router.dart';
import 'package:sare_kiosk/core/storage/session_store.dart';
import 'package:sare_kiosk/core/utils/language_helper.dart';
import 'package:sare_kiosk/features/cart/data/repositories/cart_repository.dart';
import 'package:sare_kiosk/features/cart/data/repositories/local_smart_cart_engine.dart';
import 'package:sare_kiosk/features/cart/presentation/cubit/cart_cubit.dart';
import 'package:sare_kiosk/features/check_in/presentation/screens/welcome_check_in_screen.dart';
import 'package:sare_kiosk/features/receipt/presentation/screens/receipt_screen.dart';
import 'package:sare_kiosk/features/session/data/models/session_models.dart';
import 'package:sare_kiosk/features/session/data/repositories/session_repository.dart';
import 'package:sare_kiosk/features/session/presentation/cubit/session_cubit.dart';
import 'package:sare_kiosk/l10n/app_localizations.dart';
import 'package:sare_kiosk/l10n/app_localizations_ar.dart';
import 'package:sare_kiosk/l10n/app_localizations_en.dart';
import 'package:shared_preferences/shared_preferences.dart';

import 'cart_hub_client_test.dart';

void _setKioskViewport(WidgetTester tester) {
  tester.view.physicalSize = const Size(1280, 800);
  tester.view.devicePixelRatio = 1.0;
  addTearDown(tester.view.resetPhysicalSize);
  addTearDown(tester.view.resetDevicePixelRatio);
}

Widget _wrapRouter({
  required SessionCubit sessionCubit,
  required CartCubit cartCubit,
  required String initialLocation,
}) {
  final themeCubit = ThemeCubit();
  final localeCubit = LocaleCubit();
  final router = buildAppRouter(
    initialLocation: initialLocation,
    sessionCubit: sessionCubit,
  );
  addTearDown(router.dispose);
  addTearDown(localeCubit.close);
  addTearDown(themeCubit.close);

  return MultiBlocProvider(
    providers: [
      BlocProvider<ThemeCubit>.value(value: themeCubit),
      BlocProvider<LocaleCubit>.value(value: localeCubit),
      BlocProvider<SessionCubit>.value(value: sessionCubit),
      BlocProvider<CartCubit>.value(value: cartCubit),
    ],
    child: KioskConfigScope(
      config: const KioskConfig(hardwareToken: 'dev-token'),
      child: MaterialApp.router(
        debugShowCheckedModeBanner: false,
        locale: const Locale('en'),
        supportedLocales: AppLocalizations.supportedLocales,
        localizationsDelegates: AppLocalizations.localizationsDelegates,
        routerConfig: router,
      ),
    ),
  );
}

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();

  setUp(() {
    SharedPreferences.setMockInitialValues({});
  });

  group('Regression tests for Gate 2 empirical frontend findings', () {
    test('F-BUG-01: concurrent connect() calls must await in-flight handshake before sending invocations', () async {
      final sentBeforeHandshake = <String>[];
      var handshakeComplete = false;
      final handshakeGate = Completer<void>();

      final client = CartHubClient(
        baseUrl: 'http://localhost:5000',
        autoReconnect: false,
        transportFactory: (uri) async => FakeCartHubTransport()
          ..onClientFrame = (raw, self) {
            final map = jsonDecode(raw) as Map<String, dynamic>;
            if (map['protocol'] == 'json') {
              handshakeGate.future.then((_) {
                handshakeComplete = true;
                self.pushFrame({});
              });
            } else {
              if (!handshakeComplete) {
                sentBeforeHandshake.add(raw);
              }
              if (map['type'] == 1) {
                self.pushFrame({
                  'type': 3,
                  'invocationId': map['invocationId'],
                  'result': null,
                });
              }
            }
          },
      );
      addTearDown(client.dispose);

      final f1 = client.connect();
      await Future<void>.delayed(const Duration(milliseconds: 10));
      final f2 =
          client.connect().then((_) => client.joinCartGroup('CART-01', 'tok'));

      await Future<void>.delayed(const Duration(milliseconds: 20));
      handshakeGate.complete();
      await f1;
      await f2;

      expect(
        sentBeforeHandshake,
        isEmpty,
        reason:
            'Concurrent connect() must await the active handshake instead of returning early.',
      );
    });

    test('F-BUG-02: dispose() fails pending invoke() futures immediately instead of hanging until invokeTimeout', () async {
      final client = CartHubClient(
        baseUrl: 'http://localhost:5000',
        autoReconnect: false,
        invokeTimeout: const Duration(seconds: 5),
        transportFactory: (uri) async => FakeCartHubTransport()
          ..onClientFrame = (raw, self) {
            final map = jsonDecode(raw) as Map<String, dynamic>;
            if (map['protocol'] == 'json') {
              self.pushFrame({});
            }
          },
      );

      await client.connect();
      final sw = Stopwatch()..start();
      final invokeFuture = client.startSession().then<Object?>(
            (v) => v,
            onError: (Object e) {
              sw.stop();
              return e;
            },
          );

      await Future<void>.delayed(const Duration(milliseconds: 20));
      await client.dispose();
      await invokeFuture;

      expect(
        sw.elapsedMilliseconds,
        lessThan(1000),
        reason:
            'disconnect()/dispose() must fail pending invocations immediately.',
      );
    });

    test('F-BUG-03: SessionRepository.getActiveByCart succeeds even when CartHubClient is already joined', () async {
      final hub = CartHubClient(
        baseUrl: 'http://localhost:5000',
        autoReconnect: false,
        transportFactory: (uri) async => FakeCartHubTransport()
          ..onClientFrame = (raw, self) {
            final map = jsonDecode(raw) as Map<String, dynamic>;
            if (map['protocol'] == 'json') {
              self.pushFrame({});
            } else if (map['type'] == 1 && map['target'] == 'JoinCartGroup') {
              self.pushFrame({
                'type': 3,
                'invocationId': map['invocationId'],
                'result': {
                  'sessionId': 'sess-active-1',
                  'cartId': 'CART-01',
                  'status': 'open',
                  'totalMinor': 6500,
                  'itemsCount': 1,
                  'startedAt': '2026-12-01T10:00:00Z',
                  'updatedAt': '2026-12-01T10:00:00Z',
                  'version': '639001800000000000',
                  'items': <Object>[],
                },
              });
            } else if (map['type'] == 1 &&
                map['target'] == 'UpdateCartTelemetry') {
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
            }
          },
      );
      addTearDown(hub.dispose);

      final api = ApiClient(
        baseUrl: 'http://localhost:5000',
        httpClient: MockClient((_) async => http.Response('{}', 401)),
      );
      addTearDown(api.close);

      final repo = SessionRepository(
        api,
        LocalSmartCartEngine(),
        hub,
        const KioskConfig(hardwareToken: 'dev-token'),
        SessionStore(),
      );

      final first = await repo.getActiveByCart('CART-01');
      expect(first.isRight, isTrue);

      final second = await repo.getActiveByCart('CART-01');
      expect(
        second.isRight,
        isTrue,
        reason:
            'getActiveByCart must re-sync active session even when already joined to the cart group.',
      );
    });

    test('F-BUG-04: CartRepository.removeItem caches partial server progress when a multi-unit loop fails mid-way', () async {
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
            if (map['target'] == 'RemoveSessionItem') {
              final args = map['arguments'] as List;
              final unitId = args[1] as String;
              if (unitId == 'u1') {
                self.pushFrame({
                  'type': 3,
                  'invocationId': map['invocationId'],
                  'result': {
                    'sessionId': 'sess-1',
                    'cartId': 'CART-01',
                    'status': 'open',
                    'totalMinor': 13000,
                    'itemsCount': 2,
                    'startedAt': '2026-12-01T10:00:00Z',
                    'updatedAt': '2026-12-01T10:02:00Z',
                    'version': '639001801200000000',
                    'items': [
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
                        'removalRequestedAt': '2026-12-01T10:02:00Z',
                        'addedAt': '2026-12-01T10:00:00Z',
                      },
                      {
                        'id': 'u2',
                        'variantId': 'v1',
                        'productId': 'p1',
                        'barcode': '6223000123456',
                        'nameAr': 'تونا',
                        'nameEn': 'Tuna',
                        'unitPriceMinor': 6500,
                        'expectedWeightG': 180,
                        'source': 1,
                        'basketPresence': 1,
                        'addedAt': '2026-12-01T10:01:00Z',
                      },
                    ],
                  },
                });
              } else {
                self.pushFrame({
                  'type': 3,
                  'invocationId': map['invocationId'],
                  'error': 'CONFLICT: Concurrent edit on u2',
                });
              }
            }
          },
      );
      addTearDown(hub.dispose);
      await hub.connect();

      final engine = LocalSmartCartEngine();
      engine.cacheSession(SessionSummary.fromJson(const {
        'sessionId': 'sess-1',
        'cartId': 'CART-01',
        'status': 'open',
        'totalMinor': 13000,
        'itemsCount': 2,
        'startedAt': '2026-12-01T10:00:00Z',
        'updatedAt': '2026-12-01T10:01:00Z',
        'items': [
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
          {
            'id': 'u2',
            'variantId': 'v1',
            'productId': 'p1',
            'barcode': '6223000123456',
            'nameAr': 'تونا',
            'nameEn': 'Tuna',
            'unitPriceMinor': 6500,
            'expectedWeightG': 180,
            'source': 1,
            'basketPresence': 1,
            'addedAt': '2026-12-01T10:01:00Z',
          },
        ],
      }));

      final api = ApiClient(
        baseUrl: 'http://localhost:5000',
        httpClient: MockClient((_) async => http.Response('{}', 200)),
      );
      addTearDown(api.close);

      final repo = CartRepository(
        api,
        engine,
        hub,
        const KioskConfig(hardwareToken: 't'),
        SessionStore(),
      );

      final res = await repo.removeItem(sessionId: 'sess-1', itemId: 'u1');
      expect(res.isLeft, isTrue);
      expect(
        engine.getSession('sess-1')!.items.single.pendingRemovalIds,
        ['u1'],
        reason:
            'Partial server mutations in removeItem must still update local cache.',
      );
    });

    testWidgets('F-BUG-05: CartCubit clears stale activePaymentTx & paymentError when SessionCubit resets between trips', (tester) async {
      _setKioskViewport(tester);
      late FakeCartHubTransport transport;

      final hub = CartHubClient(
        baseUrl: 'http://localhost:5000',
        autoReconnect: false,
        transportFactory: (uri) async {
          transport = FakeCartHubTransport()
            ..onClientFrame = (raw, self) {
              final map = jsonDecode(raw) as Map<String, dynamic>;
              if (map['protocol'] == 'json') {
                self.pushFrame({});
                return;
              }
              if (map['type'] != 1) return;
              final target = map['target'] as String;
              if (target == 'JoinCartGroup') {
                self.pushFrame({
                  'type': 3,
                  'invocationId': map['invocationId'],
                  'result': null,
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
              } else if (target == 'GetPaymentMethods') {
                self.pushFrame({
                  'type': 3,
                  'invocationId': map['invocationId'],
                  'result': {
                    'currency': 'EGP',
                    'methods': [
                      {
                        'code': 'mock_qr',
                        'providerKey': 'mock_qr',
                        'nameAr': 'QR',
                        'nameEn': 'Mock QR',
                        'sortOrder': 1,
                        'isEligibleForCurrentContext': true,
                      }
                    ],
                  },
                });
              } else if (target == 'InitiatePayment') {
                self.pushFrame({
                  'type': 3,
                  'invocationId': map['invocationId'],
                  'result': {
                    'payment': {
                      'id': 'pay-trip-1',
                      'purpose': 0,
                      'sessionId': 'sess-trip-1',
                      'paymentMethodCode': 'mock_qr',
                      'providerKey': 'mock_qr',
                      'amountMinor': 6500,
                      'currency': 'EGP',
                      'status': 0,
                      'idempotencyKey': 'idem-1',
                      'referenceCode': 'SARE-TRIP1',
                      'actionType': 1,
                      'actionPayload': 'https://sare.local/qr/trip1',
                      'createdAtUtc': '2026-12-01T10:02:00Z',
                    },
                    'session': {
                      'sessionId': 'sess-trip-1',
                      'cartId': 'CART-01',
                      'status': 'open',
                      'totalMinor': 6500,
                      'itemsCount': 1,
                      'startedAt': '2026-12-01T10:00:00Z',
                      'updatedAt': '2026-12-01T10:02:00Z',
                      'version': '639001801200000000',
                      'basketState': 0,
                      'expectedBasketWeightG': 180,
                      'canCheckout': true,
                      'items': <Object>[],
                      'activePayment': {
                        'paymentId': 'pay-trip-1',
                        'paymentMethodCode': 'mock_qr',
                        'providerKey': 'mock_qr',
                        'amountMinor': 6500,
                        'currency': 'EGP',
                        'status': 0,
                        'referenceCode': 'SARE-TRIP1',
                        'actionType': 1,
                        'actionPayload': 'https://sare.local/qr/trip1',
                        'createdAtUtc': '2026-12-01T10:02:00Z',
                      },
                    },
                  },
                });
              }
            };
          return transport;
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
      final sc =
          SessionCubit(SessionRepository(api, engine, hub, cfg, store), store);
      final cc = CartCubit(CartRepository(api, engine, hub, cfg, store), sc);
      addTearDown(() async {
        await cc.close();
        await sc.close();
      });

      sc.setSession(SessionSummary.fromJson(const {
        'sessionId': 'sess-trip-1',
        'cartId': 'CART-01',
        'status': 'open',
        'totalMinor': 6500,
        'itemsCount': 1,
        'startedAt': '2026-12-01T10:00:00Z',
        'updatedAt': '2026-12-01T10:01:00Z',
        'version': '639001800600000000',
        'basketState': 0,
        'expectedBasketWeightG': 180,
        'canCheckout': true,
        'items': <Object>[],
      }));

      await tester.pumpWidget(_wrapRouter(
        sessionCubit: sc,
        cartCubit: cc,
        initialLocation: '${AppRoutes.checkout}?sessionId=sess-trip-1',
      ));
      await tester.pumpAndSettle();
      await tester.tap(find.text('Confirm'));
      await tester.pumpAndSettle();
      expect(cc.state.activePaymentTx?.id, 'pay-trip-1');

      transport.pushFrame({
        'type': 1,
        'target': 'CheckoutSuccess',
        'arguments': [
          {
            'cartId': 'CART-01',
            'sessionId': 'sess-trip-1',
            'totalPaidMinor': 6500,
            'receiptHash': 'REC-1',
            'timestamp': '2026-12-01T10:03:00Z',
          },
        ],
      });
      await tester.pumpAndSettle();
      expect(find.byType(ReceiptScreen), findsOneWidget);

      await tester.tap(find.text('Done — Return to Welcome Screen'));
      await tester.pumpAndSettle();
      expect(find.byType(WelcomeCheckInScreen), findsOneWidget);

      expect(
        cc.state.activePaymentTx,
        isNull,
        reason:
            'CartCubit must reset per-session UI state when SessionCubit resets.',
      );
    });

    test('B-FE-01: 2nd online session resets movement sequence to 1 instead of reusing session 1 counter', () async {
      final recordedSequences = <(String sessionId, int sequence)>[];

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
            if (target == 'JoinCartGroup') {
              self.pushFrame({
                'type': 3,
                'invocationId': map['invocationId'],
                'result': null,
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
            } else if (target == 'ReportCartMovement') {
              final sid = args[0] as String;
              final req = args[1] as Map<String, dynamic>;
              final seq = req['sequence'] as int;
              recordedSequences.add((sid, seq));
              self.pushFrame({
                'type': 3,
                'invocationId': map['invocationId'],
                'result': {
                  'eventId': req['eventId'],
                  'nextSequence': seq + 1,
                  'movement': {
                    'movementId': req['movementId'],
                    'status': 'Accepted',
                    'items': <Object>[],
                  },
                  'session': {
                    'sessionId': sid,
                    'cartId': 'CART-01',
                    'status': 'open',
                    'totalMinor': 6500,
                    'itemsCount': 1,
                    'startedAt': '2026-12-01T10:00:00Z',
                    'updatedAt': '2026-12-01T10:01:00Z',
                    'version': '639001800600000000',
                    'lastMovementSequence': seq,
                    'basketWeightG': 180,
                    'expectedBasketWeightG': 180,
                    'basketState': 0,
                    'canCheckout': true,
                    'items': <Object>[],
                  },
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
        httpClient: MockClient((_) async => http.Response(
              jsonEncode({
                'id': 'v1',
                'productId': 'p1',
                'categoryId': 'c1',
                'productNameAr': 'تونا',
                'productNameEn': 'Tuna',
                'barcode': '6223000123456',
                'priceMinor': 6500,
                'weightG': 180,
              }),
              200,
            )),
      );
      addTearDown(api.close);

      final engine = LocalSmartCartEngine();
      final store = SessionStore();
      const cfg = KioskConfig(hardwareToken: 'dev-token', isScaleReady: true);
      final cartRepo = CartRepository(api, engine, hub, cfg, store);

      // Session 1: 2 movements (sequences 1, 2)
      engine.cacheSession(SessionSummary.fromJson(const {
        'sessionId': 'sess-trip-1',
        'cartId': 'CART-01',
        'status': 'open',
        'totalMinor': 0,
        'itemsCount': 0,
        'startedAt': '2026-12-01T10:00:00Z',
        'updatedAt': '2026-12-01T10:00:00Z',
        'lastMovementSequence': 0,
        'items': <Object>[],
      }));
      await cartRepo.addItem(sessionId: 'sess-trip-1', barcode: '6223000123456');
      await cartRepo.addItem(sessionId: 'sess-trip-1', barcode: '6223000123456');

      await store.clearSession();

      // Session 2 on same singleton CartRepository: must start at sequence 1!
      engine.cacheSession(SessionSummary.fromJson(const {
        'sessionId': 'sess-trip-2',
        'cartId': 'CART-01',
        'status': 'open',
        'totalMinor': 0,
        'itemsCount': 0,
        'startedAt': '2026-12-01T10:10:00Z',
        'updatedAt': '2026-12-01T10:10:00Z',
        'lastMovementSequence': 0,
        'items': <Object>[],
      }));
      await cartRepo.addItem(sessionId: 'sess-trip-2', barcode: '6223000123456');

      expect(recordedSequences, [
        ('sess-trip-1', 1),
        ('sess-trip-1', 2),
        ('sess-trip-2', 1),
      ]);
    });

    test('B-FE-02: RegisterCart-provisioned 32-char cartId does not re-join on every scan', () async {
      const provisionedCartId = 'a1b2c3d4e5f60718293a4b5c6d7e8f90';
      var joinCount = 0;
      var registerCount = 0;

      final hub = CartHubClient(
        baseUrl: 'http://localhost:5000',
        sessionStore: SessionStore(),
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
            if (target == 'RegisterCart') {
              registerCount++;
              self.pushFrame({
                'type': 3,
                'invocationId': map['invocationId'],
                'result': {
                  'cartId': provisionedCartId,
                  'hardwareToken': 'prov-tok-1',
                  'status': 'active',
                  'swVersion': '1.0.0',
                },
              });
            } else if (target == 'JoinCartGroup') {
              joinCount++;
              self.pushFrame({
                'type': 3,
                'invocationId': map['invocationId'],
                'result': {
                  'sessionId': 'sess-prov-1',
                  'cartId': provisionedCartId,
                  'status': 'open',
                  'totalMinor': 0,
                  'itemsCount': 0,
                  'startedAt': '2026-12-01T10:00:00Z',
                  'updatedAt': '2026-12-01T10:00:00Z',
                  'version': '639001800000000000',
                  'items': <Object>[],
                },
              });
            } else if (target == 'UpdateCartTelemetry') {
              self.pushFrame({
                'type': 3,
                'invocationId': map['invocationId'],
                'result': {
                  'cartId': provisionedCartId,
                  'status': 'active',
                  'nextReportIntervalSeconds': 60,
                  'acknowledgedAt': '2026-12-01T10:00:00Z',
                },
              });
            } else if (target == 'ReportCartMovement') {
              final req = (map['arguments'] as List)[1] as Map<String, dynamic>;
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
                  'session': {
                    'sessionId': 'sess-prov-1',
                    'cartId': provisionedCartId,
                    'status': 'open',
                    'totalMinor': 6500,
                    'itemsCount': 1,
                    'startedAt': '2026-12-01T10:00:00Z',
                    'updatedAt': '2026-12-01T10:01:00Z',
                    'version': '639001800600000000',
                    'lastMovementSequence': req['sequence'],
                    'basketWeightG': 180,
                    'expectedBasketWeightG': 180,
                    'basketState': 0,
                    'canCheckout': true,
                    'items': <Object>[],
                  },
                },
              });
            }
          },
      );
      addTearDown(hub.dispose);

      final api = ApiClient(
        baseUrl: 'http://localhost:5000',
        httpClient: MockClient((_) async => http.Response(
              jsonEncode({
                'id': 'v1',
                'productId': 'p1',
                'categoryId': 'c1',
                'productNameAr': 'تونا',
                'productNameEn': 'Tuna',
                'barcode': '6223000123456',
                'priceMinor': 6500,
                'weightG': 180,
              }),
              200,
            )),
      );
      addTearDown(api.close);

      final store = SessionStore();
      final engine = LocalSmartCartEngine();
      const cfg = KioskConfig(cartId: 'CART-01', hardwareToken: null);
      final sessionRepo = SessionRepository(api, engine, hub, cfg, store);
      final cartRepo = CartRepository(api, engine, hub, cfg, store);

      // Start session with default config cartId ('CART-01'); RegisterCart provisions 32-char cartId.
      final startRes = await sessionRepo.startSession(cartId: 'CART-01');
      expect(startRes.isRight, isTrue);
      expect(registerCount, 1);
      expect(joinCount, 1);
      expect(hub.joinedCartId, provisionedCartId);

      // Subsequent scans (passing either provisionedCartId or default 'CART-01') must NOT re-join!
      await cartRepo.addItem(
        sessionId: 'sess-prov-1',
        barcode: '6223000123456',
      );
      await hub.ensureConnectedAndJoined(cartId: 'CART-01');
      expect(registerCount, 1);
      expect(joinCount, 1);

      // Explicit session lookup via SessionRepository still refreshes from server.
      final activeRes = await sessionRepo.getActiveByCart('CART-01');
      expect(activeRes.isRight, isTrue);
      expect(joinCount, 2);
    });

    test('LanguageHelper localizes extended checkout & audit backend error codes', () {
      final l10nAr = AppLocalizationsAr();
      final l10nEn = AppLocalizationsEn();
      const codes = [
        'EMPTY_CART',
        'SESSION_CLOSED',
        'SESSION_ALREADY_PAID',
        'AMOUNT_MISMATCH',
        'PAYMENT_METHOD_NOT_CONFIGURED',
        'PAYMENT_METHOD_UNAVAILABLE',
        'AUDIT_ACTIVE',
      ];
      for (final code in codes) {
        final enMsg = LanguageHelper.localizeError('$code: detail', l10nEn, 'en');
        final arMsg = LanguageHelper.localizeError('$code: detail', l10nAr, 'ar');
        expect(enMsg, isNotEmpty);
        expect(arMsg, isNot(l10nAr.networkError),
            reason: '$code must have dedicated Arabic translation.');
      }
    });
  });
}
