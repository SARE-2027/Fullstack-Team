import 'dart:async';
import 'dart:convert';

import 'package:flutter_test/flutter_test.dart';
import 'package:sare_kiosk/core/api/cart_hub_client.dart';
import 'package:sare_kiosk/core/storage/session_store.dart';
import 'package:shared_preferences/shared_preferences.dart';

class FakeCartHubTransport implements CartHubTransport {
  final StreamController<String> _incomingCtrl =
      StreamController<String>.broadcast();
  final Completer<void> _doneCompleter = Completer<void>();
  final List<String> sentFrames = [];
  bool closed = false;

  void Function(String frame, FakeCartHubTransport self)? onClientFrame;

  @override
  Stream<String> get incoming => _incomingCtrl.stream;

  @override
  Future<void> get done => _doneCompleter.future;

  @override
  Future<void> send(String data) async {
    sentFrames.add(data);
    final parts = data.split(kSignalRRecordSeparator);
    for (final p in parts) {
      if (p.trim().isNotEmpty) {
        onClientFrame?.call(p, this);
      }
    }
  }

  void pushRaw(String chunk) {
    if (!_incomingCtrl.isClosed) {
      _incomingCtrl.add(chunk);
    }
  }

  void pushFrame(Map<String, dynamic> frame) {
    pushRaw('${jsonEncode(frame)}$kSignalRRecordSeparator');
  }

  void dropConnection() {
    if (!_incomingCtrl.isClosed) {
      _incomingCtrl.close();
    }
    if (!_doneCompleter.isCompleted) {
      _doneCompleter.complete();
    }
  }

  @override
  Future<void> close() async {
    closed = true;
    dropConnection();
  }
}

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();

  setUp(() {
    SharedPreferences.setMockInitialValues({});
  });

  group('CartHubClient — SignalR JSON Hub Protocol', () {
    test('completes handshake across split \\x1e chunks and correlates invocations', () async {
      late FakeCartHubTransport transport;
      final client = CartHubClient(
        baseUrl: 'http://localhost:5000',
        autoReconnect: false,
        transportFactory: (uri) async {
          expect(uri.toString(), 'ws://localhost:5000/hubs/cart');
          transport = FakeCartHubTransport()
            ..onClientFrame = (raw, self) {
              final map = jsonDecode(raw) as Map<String, dynamic>;
              if (map['protocol'] == 'json') {
                // Split `{}\x1e` across two chunks
                self.pushRaw('{');
                self.pushRaw('}$kSignalRRecordSeparator');
              } else if (map['type'] == 1 && map['target'] == 'StartSession') {
                self.pushFrame({
                  'type': 3,
                  'invocationId': map['invocationId'],
                  'result': {
                    'sessionId': 'sess-1',
                    'cartId': 'CART-01',
                    'status': 'open',
                    'totalMinor': 0,
                    'itemsCount': 0,
                    'startedAt': '2026-12-01T10:00:00Z',
                    'updatedAt': '2026-12-01T10:00:00Z',
                    'version': '639001800000000000',
                    'items': <Object>[],
                  },
                });
              }
            };
          return transport;
        },
      );
      addTearDown(client.dispose);

      await client.connect();
      expect(client.isConnected, isTrue);

      final session = await client.startSession();
      expect(session.sessionId, 'sess-1');
      expect(session.version, '639001800000000000');
    });

    test('parses HubException CODE: message prefixes accurately', () async {
      final client = CartHubClient(
        baseUrl: 'http://localhost:5000',
        autoReconnect: false,
        transportFactory: (uri) async => FakeCartHubTransport()
          ..onClientFrame = (raw, self) {
            final map = jsonDecode(raw) as Map<String, dynamic>;
            if (map['protocol'] == 'json') {
              self.pushFrame({});
            } else if (map['type'] == 1) {
              self.pushFrame({
                'type': 3,
                'invocationId': map['invocationId'],
                'error':
                    "An unexpected error occurred invoking 'JoinCartGroup' on the server. HubException: INVALID_CART_TOKEN: Bad token.",
              });
            }
          },
      );
      addTearDown(client.dispose);

      await client.connect();
      await expectLater(
        client.joinCartGroup('CART-01', 'bad'),
        throwsA(
          isA<HubInvocationException>()
              .having((e) => e.code, 'code', 'INVALID_CART_TOKEN')
              .having((e) => e.message, 'message', 'Bad token.'),
        ),
      );
    });

    test('maps unprefixed Arabic JoinCartGroup HubException to INVALID_CART_TOKEN',
        () {
      final unregistered = HubInvocationException(
        "An unexpected error occurred invoking 'JoinCartGroup' on the server. HubException: العربة CART-01 غير مسجلة في النظام",
      );
      expect(unregistered.code, 'INVALID_CART_TOKEN');
      expect(unregistered.message, 'العربة CART-01 غير مسجلة في النظام');

      final invalidToken = HubInvocationException(
        'HubException: رمز مصادقة العربة غير صالح للاتصال بالقناة',
      );
      expect(invalidToken.code, 'INVALID_CART_TOKEN');
      expect(invalidToken.message, 'رمز مصادقة العربة غير صالح للاتصال بالقناة');
    });

    test('emits SessionUpdated and CheckoutSuccess server events', () async {
      late FakeCartHubTransport transport;
      final client = CartHubClient(
        baseUrl: 'http://localhost:5000',
        autoReconnect: false,
        transportFactory: (uri) async {
          transport = FakeCartHubTransport()
            ..onClientFrame = (raw, self) {
              final map = jsonDecode(raw) as Map<String, dynamic>;
              if (map['protocol'] == 'json') self.pushFrame({});
            };
          return transport;
        },
      );
      addTearDown(client.dispose);

      await client.connect();

      final sessionsFuture = client.sessionUpdatedStream.first;
      final checkoutFuture = client.checkoutSuccessStream.first;

      transport.pushFrame({
        'type': 1,
        'target': 'SessionUpdated',
        'arguments': [
          {
            'sessionId': 'sess-99',
            'cartId': 'CART-01',
            'status': 'open',
            'totalMinor': 6500,
            'itemsCount': 1,
            'startedAt': '2026-12-01T10:00:00Z',
            'updatedAt': '2026-12-01T10:01:00Z',
            'items': <Object>[],
          },
        ],
      });

      transport.pushFrame({
        'type': 1,
        'target': 'CheckoutSuccess',
        'arguments': [
          {
            'cartId': 'CART-01',
            'sessionId': 'sess-99',
            'totalPaidMinor': 6500,
            'receiptHash': 'REC-99',
            'timestamp': '2026-12-01T10:02:00Z',
          },
        ],
      });

      final updated = await sessionsFuture;
      final paid = await checkoutFuture;
      expect(updated.sessionId, 'sess-99');
      expect(updated.totalMinor, 6500);
      expect(paid.receiptHash, 'REC-99');
      expect(paid.totalPaidMinor, 6500);
    });

    test('persists RegisterCart credentials and sends JoinCartGroup + reconnect resync', () async {
      final store = SessionStore();
      var connections = 0;
      final joinedCarts = <String>[];

      final client = CartHubClient(
        baseUrl: 'https://kiosk.sare.local',
        sessionStore: store,
        autoReconnect: true,
        transportFactory: (uri) async {
          connections++;
          expect(uri.scheme, 'wss');
          return FakeCartHubTransport()
            ..onClientFrame = (raw, self) {
              final map = jsonDecode(raw) as Map<String, dynamic>;
              if (map['protocol'] == 'json') {
                self.pushFrame({});
                return;
              }
              if (map['type'] != 1) return;
              final target = map['target'];
              if (target == 'RegisterCart') {
                self.pushFrame({
                  'type': 3,
                  'invocationId': map['invocationId'],
                  'result': {
                    'cartId': 'CART-NEW',
                    'hardwareToken': 'tok-secret-123',
                    'status': 'active',
                    'swVersion': '1.0.0',
                  },
                });
              } else if (target == 'JoinCartGroup') {
                final args = map['arguments'] as List;
                joinedCarts.add('${args[0]}:${args[1]}');
                self.pushFrame({
                  'type': 3,
                  'invocationId': map['invocationId'],
                  'result': null,
                });
                // Simulate drop right after first join to verify auto-reconnect resync
                if (connections == 1) {
                  scheduleMicrotask(self.dropConnection);
                }
              } else if (target == 'UpdateCartTelemetry') {
                self.pushFrame({
                  'type': 3,
                  'invocationId': map['invocationId'],
                  'result': {
                    'cartId': 'CART-NEW',
                    'status': 'active',
                    'nextReportIntervalSeconds': 30,
                    'acknowledgedAt': '2026-12-01T10:00:00Z',
                  },
                });
              }
            };
        },
      );
      addTearDown(client.dispose);

      await client.ensureConnectedAndJoined(cartId: 'CART-01');
      final saved = await store.loadProvisionedCredentials();
      expect(saved?.cartId, 'CART-NEW');
      expect(saved?.hardwareToken, 'tok-secret-123');

      // Wait ~1.2s for exponential backoff reconnect + JoinCartGroup resync
      await Future<void>.delayed(const Duration(milliseconds: 1300));
      expect(connections, greaterThanOrEqualTo(2));
      expect(joinedCarts.length, greaterThanOrEqualTo(2));
      expect(joinedCarts.every((e) => e == 'CART-NEW:tok-secret-123'), isTrue);
    });
  });
}
