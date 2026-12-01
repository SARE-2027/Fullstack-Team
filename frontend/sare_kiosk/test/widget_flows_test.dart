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
import 'package:sare_kiosk/features/cart/data/repositories/cart_repository.dart';
import 'package:sare_kiosk/features/cart/data/repositories/local_smart_cart_engine.dart';
import 'package:sare_kiosk/features/cart/presentation/cubit/cart_cubit.dart';
import 'package:sare_kiosk/features/check_in/presentation/screens/welcome_check_in_screen.dart';
import 'package:sare_kiosk/features/checkout/presentation/screens/checkout_screen.dart';
import 'package:sare_kiosk/features/receipt/presentation/screens/receipt_screen.dart';
import 'package:sare_kiosk/features/session/data/models/session_models.dart';
import 'package:sare_kiosk/features/session/data/repositories/session_repository.dart';
import 'package:sare_kiosk/features/session/presentation/cubit/session_cubit.dart';
import 'package:sare_kiosk/l10n/app_localizations.dart';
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
  Locale locale = const Locale('en'),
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
        locale: locale,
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

  group('Router & Checkout edge-case guards', () {
    testWidgets('/receipt without sessionId or receiptHash redirects safely to WelcomeCheckInScreen', (tester) async {
      _setKioskViewport(tester);
      final api = ApiClient(
        baseUrl: 'http://localhost:5000',
        httpClient: MockClient((_) async => throw http.ClientException('offline')),
      );
      addTearDown(api.close);
      final engine = LocalSmartCartEngine();
      final store = SessionStore();
      final sc = SessionCubit(SessionRepository(api, engine), store);
      final cc = CartCubit(CartRepository(api, engine), sc);
      addTearDown(() async {
        await cc.close();
        await sc.close();
      });

      await tester.pumpWidget(_wrapRouter(
        sessionCubit: sc,
        cartCubit: cc,
        initialLocation: AppRoutes.receipt,
      ));
      await tester.pumpAndSettle();

      expect(find.byType(WelcomeCheckInScreen), findsOneWidget);
      expect(find.byType(ReceiptScreen), findsNothing);
    });

    testWidgets('CheckoutScreen shows error and Retry/Back UI when session hydrate fails', (tester) async {
      _setKioskViewport(tester);
      final api = ApiClient(
        baseUrl: 'http://localhost:5000',
        httpClient: MockClient((_) async => http.Response('{"message":"not found"}', 404)),
      );
      addTearDown(api.close);
      final engine = LocalSmartCartEngine();
      final store = SessionStore();
      final sc = SessionCubit(SessionRepository(api, engine), store);
      final cc = CartCubit(CartRepository(api, engine), sc);
      addTearDown(() async {
        await cc.close();
        await sc.close();
      });

      await tester.pumpWidget(_wrapRouter(
        sessionCubit: sc,
        cartCubit: cc,
        initialLocation: '${AppRoutes.checkout}?sessionId=missing-sess',
      ));
      await tester.pumpAndSettle();

      expect(find.byType(CheckoutScreen), findsOneWidget);
      expect(find.text('Unable to load session for checkout'), findsOneWidget);
      expect(find.text('Retry'), findsOneWidget);
      expect(find.text('Back to Cart'), findsOneWidget);
    });

    testWidgets('CheckoutScreen blocks payment when !session.canCheckout', (tester) async {
      _setKioskViewport(tester);
      final api = ApiClient(
        baseUrl: 'http://localhost:5000',
        httpClient: MockClient((_) async => http.Response('{}', 200)),
      );
      addTearDown(api.close);
      final engine = LocalSmartCartEngine();
      final store = SessionStore();
      final sc = SessionCubit(SessionRepository(api, engine), store);
      final cc = CartCubit(CartRepository(api, engine), sc);
      addTearDown(() async {
        await cc.close();
        await sc.close();
      });

      sc.setSession(SessionSummary.fromJson(const {
        'sessionId': 'sess-pending',
        'cartId': 'CART-01',
        'status': 'open',
        'totalMinor': 6500,
        'itemsCount': 1,
        'startedAt': '2026-12-01T10:00:00Z',
        'updatedAt': '2026-12-01T10:01:00Z',
        'basketState': 2, // NeedsStaff
        'canCheckout': false,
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
            'addedAt': '2026-12-01T10:01:00Z',
          }
        ],
      }));

      await tester.pumpWidget(_wrapRouter(
        sessionCubit: sc,
        cartCubit: cc,
        initialLocation: '${AppRoutes.checkout}?sessionId=sess-pending',
      ));
      await tester.pumpAndSettle();

      expect(find.text('Resolve pending basket checks before checkout'), findsWidgets);
      expect(find.text('Back to Cart'), findsOneWidget);
    });
  });

  group('Online CartScreen & CheckoutScreen SignalR flows', () {
    testWidgets('CartScreen shows pending removal badge, Keep Item undo, RequestStaff, and handles paid closure', (tester) async {
      _setKioskViewport(tester);
      late FakeCartHubTransport transport;
      final hubCalls = <String>[];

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
              hubCalls.add(target);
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
              } else if (target == 'CancelItemRemoval') {
                self.pushFrame({
                  'type': 3,
                  'invocationId': map['invocationId'],
                  'result': {
                    'sessionId': 'sess-online-1',
                    'cartId': 'CART-01',
                    'status': 'open',
                    'totalMinor': 6500,
                    'itemsCount': 1,
                    'startedAt': '2026-12-01T10:00:00Z',
                    'updatedAt': '2026-12-01T10:02:00Z',
                    'version': '639001801200000000',
                    'canCheckout': true,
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
                        'removalRequestedAt': null,
                        'addedAt': '2026-12-01T10:01:00Z',
                      }
                    ],
                  },
                });
              } else if (target == 'RequestStaff') {
                self.pushFrame({
                  'type': 3,
                  'invocationId': map['invocationId'],
                  'result': {
                    'eventId': 'ev-1',
                    'nextSequence': 2,
                    'movement': {
                      'movementId': 'm-1',
                      'status': 'NeedsConfirmation',
                      'items': <Object>[],
                    },
                    'session': {
                      'sessionId': 'sess-online-1',
                      'cartId': 'CART-01',
                      'status': 'open',
                      'totalMinor': 6500,
                      'itemsCount': 1,
                      'startedAt': '2026-12-01T10:00:00Z',
                      'updatedAt': '2026-12-01T10:03:00Z',
                      'version': '639001801800000000',
                      'basketState': 2, // NeedsStaff
                      'canCheckout': false,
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
                          'addedAt': '2026-12-01T10:01:00Z',
                        }
                      ],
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
      final sc = SessionCubit(SessionRepository(api, engine, hub, cfg, store), store);
      final cc = CartCubit(CartRepository(api, engine, hub, cfg, store), sc);
      addTearDown(() async {
        await cc.close();
        await sc.close();
      });

      // Seed active online session with 1 pending-removal item
      sc.setSession(SessionSummary.fromJson(const {
        'sessionId': 'sess-online-1',
        'cartId': 'CART-01',
        'status': 'open',
        'totalMinor': 6500,
        'itemsCount': 1,
        'startedAt': '2026-12-01T10:00:00Z',
        'updatedAt': '2026-12-01T10:01:00Z',
        'version': '639001800600000000',
        'canCheckout': false,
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
            'removalRequestedAt': '2026-12-01T10:01:00Z',
            'addedAt': '2026-12-01T10:01:00Z',
          }
        ],
      }));

      await tester.pumpWidget(_wrapRouter(
        sessionCubit: sc,
        cartCubit: cc,
        initialLocation: '${AppRoutes.cart}?sessionId=sess-online-1',
      ));
      await tester.pumpAndSettle();

      // Pending removal badge and Keep Item button are shown
      expect(find.text('Pending Exit'), findsOneWidget);
      expect(find.text('Keep Item'), findsOneWidget);

      // Tap Keep Item -> invokes CancelItemRemoval
      await tester.tap(find.text('Keep Item'));
      await tester.pumpAndSettle();
      expect(hubCalls, contains('CancelItemRemoval'));
      expect(find.text('Pending Exit'), findsNothing);

      // Tap Call Staff -> invokes RequestStaff on hub and shows NeedsStaff banner after dismissal
      await tester.tap(find.text('Call Staff'));
      await tester.pumpAndSettle();
      expect(hubCalls, contains('RequestStaff'));
      await tester.tap(find.text('OK'));
      await tester.pumpAndSettle();

      // Wait for banner auto-dismiss so NeedsStaff status banner surfaces
      await tester.pump(const Duration(seconds: 4));
      await tester.pumpAndSettle();
      expect(find.text('Staff Review Required'), findsOneWidget);

      // Server pushes SessionUpdated(closed, paid) -> navigates to ReceiptScreen
      transport.pushFrame({
        'type': 1,
        'target': 'SessionUpdated',
        'arguments': [
          {
            'sessionId': 'sess-online-1',
            'cartId': 'CART-01',
            'status': 'closed',
            'closeReason': 'paid',
            'totalMinor': 6500,
            'itemsCount': 1,
            'startedAt': '2026-12-01T10:00:00Z',
            'updatedAt': '2026-12-01T10:04:00Z',
            'version': '639001802400000000',
            'items': <Object>[],
            'lastPayment': {
              'paymentId': 'pay-1',
              'paymentMethodCode': 'mock_qr',
              'providerKey': 'mock_qr',
              'amountMinor': 6500,
              'currency': 'EGP',
              'status': 1,
              'receiptNumber': 'REC-PAID-1',
              'createdAtUtc': '2026-12-01T10:03:00Z',
            },
          },
        ],
      });
      await tester.pumpAndSettle();
      expect(find.byType(ReceiptScreen), findsOneWidget);
    });

    testWidgets('CheckoutScreen renders dynamic payment methods, ActivePayment QR/mock buttons, and navigates on CheckoutSuccess', (tester) async {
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
                        'nameAr': 'دفع QR تجريبي',
                        'nameEn': 'Mock QR Demo',
                        'sortOrder': 1,
                        'isEligibleForCurrentContext': true,
                      },
                    ],
                  },
                });
              } else if (target == 'InitiatePayment') {
                self.pushFrame({
                  'type': 3,
                  'invocationId': map['invocationId'],
                  'result': {
                    'payment': {
                      'id': 'pay-qr-1',
                      'purpose': 0,
                      'sessionId': 'sess-pay',
                      'paymentMethodCode': 'mock_qr',
                      'providerKey': 'mock_qr',
                      'amountMinor': 6500,
                      'currency': 'EGP',
                      'status': 0,
                      'idempotencyKey': 'idem-1',
                      'referenceCode': 'SARE-998877',
                      'actionType': 1, // QrUrl
                      'actionPayload': 'https://sare.local/pay/qr-1',
                      'createdAtUtc': '2026-12-01T10:02:00Z',
                    },
                    'session': {
                      'sessionId': 'sess-pay',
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
                          'addedAt': '2026-12-01T10:01:00Z',
                        }
                      ],
                      'activePayment': {
                        'paymentId': 'pay-qr-1',
                        'paymentMethodCode': 'mock_qr',
                        'providerKey': 'mock_qr',
                        'amountMinor': 6500,
                        'currency': 'EGP',
                        'status': 0,
                        'referenceCode': 'SARE-998877',
                        'actionType': 1,
                        'actionPayload': 'https://sare.local/pay/qr-1',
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
      final sc = SessionCubit(SessionRepository(api, engine, hub, cfg, store), store);
      final cc = CartCubit(CartRepository(api, engine, hub, cfg, store), sc);
      addTearDown(() async {
        await cc.close();
        await sc.close();
      });

      sc.setSession(SessionSummary.fromJson(const {
        'sessionId': 'sess-pay',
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
            'addedAt': '2026-12-01T10:01:00Z',
          }
        ],
      }));

      await tester.pumpWidget(_wrapRouter(
        sessionCubit: sc,
        cartCubit: cc,
        initialLocation: '${AppRoutes.checkout}?sessionId=sess-pay',
      ));
      await tester.pumpAndSettle();

      expect(find.text('Mock QR Demo'), findsOneWidget);
      await tester.tap(find.text('Confirm'));
      await tester.pumpAndSettle();

      expect(find.text('Awaiting Payment Confirmation'), findsOneWidget);
      expect(find.text('SARE-998877'), findsOneWidget);
      expect(find.text('Simulate Success (Demo)'), findsOneWidget);

      // Hub emits CheckoutSuccess -> navigates to ReceiptScreen
      transport.pushFrame({
        'type': 1,
        'target': 'CheckoutSuccess',
        'arguments': [
          {
            'cartId': 'CART-01',
            'sessionId': 'sess-pay',
            'totalPaidMinor': 6500,
            'receiptHash': 'REC-QR-1',
            'timestamp': '2026-12-01T10:03:00Z',
          },
        ],
      });
      await tester.pumpAndSettle();

      expect(find.byType(ReceiptScreen), findsOneWidget);
      expect(find.text('Payment Successful!'), findsOneWidget);
    });
  });
}
