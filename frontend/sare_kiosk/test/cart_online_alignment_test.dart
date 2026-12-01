import 'dart:convert';

import 'package:flutter_test/flutter_test.dart';
import 'package:http/http.dart' as http;
import 'package:http/testing.dart';
import 'package:sare_kiosk/core/api/api_client.dart';
import 'package:sare_kiosk/core/api/cart_hub_client.dart';
import 'package:sare_kiosk/core/config/kiosk_config_exports.dart';
import 'package:sare_kiosk/core/storage/session_store.dart';
import 'package:sare_kiosk/core/utils/language_helper.dart';
import 'package:sare_kiosk/features/cart/data/repositories/cart_repository.dart';
import 'package:sare_kiosk/features/cart/data/repositories/local_smart_cart_engine.dart';
import 'package:sare_kiosk/features/cart/presentation/cubit/cart_cubit.dart';
import 'package:sare_kiosk/features/session/data/models/session_models.dart';
import 'package:sare_kiosk/features/session/data/repositories/session_repository.dart';
import 'package:sare_kiosk/features/session/presentation/cubit/session_cubit.dart';
import 'package:sare_kiosk/l10n/app_localizations_ar.dart';
import 'package:sare_kiosk/l10n/app_localizations_en.dart';
import 'package:shared_preferences/shared_preferences.dart';

import 'cart_hub_client_test.dart';

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();

  setUp(() {
    SharedPreferences.setMockInitialValues({});
  });

  group('CartRepository online SignalR alignment', () {
    test('sends cumulative BasketWeightDto on Enter when isScaleReady=true and Weight=null when isScaleReady=false', () async {
      final recordedRequests = <String, dynamic>{};
      final invocations = <(String target, List<dynamic> args)>[];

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
            final args = (map['arguments'] as List);
            invocations.add((target, args));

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
              final req = args[1] as Map<String, dynamic>;
              recordedRequests['last'] = req;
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
                    'sessionId': 'sess-online',
                    'cartId': 'CART-01',
                    'status': 'open',
                    'totalMinor': 6500,
                    'itemsCount': 1,
                    'startedAt': '2026-12-01T10:00:00Z',
                    'updatedAt': '2026-12-01T10:01:00Z',
                    'version': '639001800600000000',
                    'lastMovementSequence': req['sequence'],
                    'basketWeightG': 280,
                    'expectedBasketWeightG': 280,
                    'basketState': 0,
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
                  },
                },
              });
            }
          },
      );
      addTearDown(hub.dispose);

      final api = ApiClient(
        baseUrl: 'http://localhost:5000',
        httpClient: MockClient((req) async {
          return http.Response(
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
          );
        }),
      );
      addTearDown(api.close);

      final engine = LocalSmartCartEngine();
      final store = SessionStore();
      const scaleConfig = KioskConfig(
        hardwareToken: 'dev-token',
        isScaleReady: true,
      );

      await hub.ensureConnectedAndJoined(
        cartId: 'CART-01',
        configuredHardwareToken: 'dev-token',
      );

      // Seed an online session with initial basketWeightG = 100
      engine.cacheSession(SessionSummary.fromJson(const {
        'sessionId': 'sess-online',
        'cartId': 'CART-01',
        'status': 'open',
        'totalMinor': 0,
        'itemsCount': 0,
        'startedAt': '2026-12-01T10:00:00Z',
        'updatedAt': '2026-12-01T10:00:00Z',
        'lastMovementSequence': 0,
        'basketWeightG': 100,
        'expectedBasketWeightG': 100,
        'items': <Object>[],
      }));

      final repoScale = CartRepository(api, engine, hub, scaleConfig, store);
      final resScale = await repoScale.addItem(
        sessionId: 'sess-online',
        barcode: '6223000123456',
      );
      expect(resScale.isRight, isTrue);

      final sentScale = recordedRequests['last'] as Map<String, dynamic>;
      expect(sentScale['sequence'], 1);
      expect(sentScale['weight'], {'beforeG': 100, 'afterG': 280, 'isStable': true});
      final scaleItems = sentScale['items'] as List;
      expect(scaleItems[0]['action'], 0); // Scan
      expect(scaleItems[0]['source'], 1); // Scanner (never Manual=2)
      expect(scaleItems[1]['action'], 1); // Enter
      expect(scaleItems[1]['source'], 1);

      // Now test !isScaleReady -> Scan only, weight == null
      const noScaleConfig = KioskConfig(
        hardwareToken: 'dev-token',
        isScaleReady: false,
      );
      final repoNoScale = CartRepository(api, engine, hub, noScaleConfig, store);
      await repoNoScale.addItem(
        sessionId: 'sess-online',
        barcode: '6223000123456',
      );
      final sentNoScale = recordedRequests['last'] as Map<String, dynamic>;
      expect(sentNoScale['sequence'], 2);
      expect(sentNoScale.containsKey('weight'), isFalse);
      final noScaleItems = sentNoScale['items'] as List;
      expect(noScaleItems, hasLength(1));
      expect(noScaleItems.single['action'], 0); // Scan
      expect(noScaleItems.single['source'], 1); // Scanner
    });

    test('coalesced online removal invokes RemoveSessionItem and CancelItemRemoval on mergedIds', () async {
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

            if (target == 'RemoveSessionItem' || target == 'CancelItemRemoval') {
              final itemId = args[1] as String;
              final isCancel = target == 'CancelItemRemoval';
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
                      'removalRequestedAt': !isCancel && itemId == 'u1'
                          ? '2026-12-01T10:02:00Z'
                          : null,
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
                      'removalRequestedAt': !isCancel && itemId == 'u2'
                          ? '2026-12-01T10:02:00Z'
                          : null,
                      'addedAt': '2026-12-01T10:01:00Z',
                    },
                  ],
                },
              });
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

      // Decrement flags one unit (u1)
      await repo.decrementItem(sessionId: 'sess-1', itemId: 'u1');
      expect(hubCalls.last.$1, 'RemoveSessionItem');
      expect(hubCalls.last.$2, ['sess-1', 'u1']);

      // Cancel removal restores u1
      await repo.cancelItemRemoval(sessionId: 'sess-1', itemIds: ['u1']);
      expect(hubCalls.last.$1, 'CancelItemRemoval');
      expect(hubCalls.last.$2, ['sess-1', 'u1']);

      // Remove entire coalesced card flags both u1 & u2
      hubCalls.clear();
      await repo.removeItem(sessionId: 'sess-1', itemId: 'u1');
      expect(hubCalls.where((c) => c.$1 == 'RemoveSessionItem').length, 2);
    });
  });

  group('CartCubit serialized scan queue & SessionStore offline persistence', () {
    test('processes 3 rapid concurrent scans sequentially without dropping any', () async {
      final api = ApiClient(
        baseUrl: 'http://localhost:5000',
        httpClient: MockClient((_) async => throw http.ClientException('offline')),
      );
      addTearDown(api.close);

      final engine = LocalSmartCartEngine();
      final store = SessionStore();
      final sessionCubit = SessionCubit(SessionRepository(api, engine), store);
      final cartCubit = CartCubit(CartRepository(api, engine, null, null, store), sessionCubit);
      addTearDown(() async {
        await cartCubit.close();
        await sessionCubit.close();
      });

      await sessionCubit.startGuestSession('CART-01');

      // Fire 3 concurrent scans without awaiting between them
      final results = await Future.wait([
        cartCubit.addItemByScan('6223000123456', measuredWeightG: 180),
        cartCubit.addItemByScan('6223000654321', measuredWeightG: 1050),
        cartCubit.addItemByScan('6223000789012', measuredWeightG: 80),
      ]);

      expect(results, [true, true, true]);
      expect(sessionCubit.state.session!.itemsCount, 3);
      expect(sessionCubit.state.session!.totalMinor, 6500 + 4500 + 1500);
    });

    test('loadPersisted restores offline snapshot intact after simulated power flicker', () async {
      final api = ApiClient(
        baseUrl: 'http://localhost:5000',
        httpClient: MockClient((_) async => throw http.ClientException('offline')),
      );
      addTearDown(api.close);

      // Boot 1: start offline session and scan an item
      final store1 = SessionStore();
      final engine1 = LocalSmartCartEngine();
      final sc1 = SessionCubit(SessionRepository(api, engine1), store1);
      final cc1 = CartCubit(CartRepository(api, engine1, null, null, store1), sc1);
      await sc1.startGuestSession('CART-01');
      await cc1.addItemByScan('6223000123456', measuredWeightG: 180);
      sc1.setSession(sc1.state.session!);
      await cc1.close();
      await sc1.close();

      // Boot 2: fresh engine & cubits, backend still unreachable
      final store2 = SessionStore();
      final engine2 = LocalSmartCartEngine();
      final sc2 = SessionCubit(SessionRepository(api, engine2), store2);
      addTearDown(sc2.close);

      await sc2.loadPersisted();
      expect(sc2.state.session, isNotNull);
      expect(sc2.state.session!.isOfflineMode, isTrue);
      expect(sc2.state.session!.itemsCount, 1);
      expect(sc2.state.session!.totalMinor, 6500);
    });
  });

  group('LanguageHelper & KioskConfig hardwareToken', () {
    test('maps backend errorCodes & HubException prefixes with Eastern Arabic digits', () {
      final l10nAr = AppLocalizationsAr();
      final l10nEn = AppLocalizationsEn();

      expect(
        LanguageHelper.localizeError(
          'HubException: INVALID_CART_TOKEN: Bad token',
          l10nEn,
          'en',
        ),
        contains('Cart authentication failed'),
      );
      expect(
        LanguageHelper.localizeError(
          'PAYMENT_ALREADY_PENDING: Pending tx exists',
          l10nAr,
          'ar',
        ),
        contains('قيد الانتظار'),
      );
      expect(
        LanguageHelper.localizeError(
          'UNKNOWN_BARCODE: No active product matching barcode "6223000999999"',
          l10nAr,
          'ar',
        ),
        contains('٦٢٢٣٠٠٠٩٩٩٩٩٩'),
      );
      expect(
        LanguageHelper.localizeError('SEQUENCE_GAP: Expected 4', l10nEn, 'en'),
        contains('sequence'),
      );
    });

    test('KioskConfig parses hardware_token and --hardware-token CLI flag', () async {
      final fromJson = KioskConfig.fromJson(const {
        'cart_id': 'CART-02',
        'hardware_token': 'hw-tok-xyz',
      });
      expect(fromJson.cartId, 'CART-02');
      expect(fromJson.hardwareToken, 'hw-tok-xyz');

      final fromCli = await KioskConfigService.load(
        args: ['--hardware-token=cli-secret-999'],
      );
      expect(fromCli.hardwareToken, 'cli-secret-999');
    });
  });
}
