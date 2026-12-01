import 'dart:async';
import 'dart:convert';
import 'dart:io';

import '../../features/session/data/models/session_models.dart';
import '../error/exceptions.dart';
import '../storage/session_store.dart';

/// SignalR JSON Hub Protocol record separator (`0x1E`).
const String kSignalRRecordSeparator = '\x1e';

enum CartHubConnectionState {
  disconnected,
  connecting,
  connected,
  joined,
}

/// Structured exception parsed from an ASP.NET Core SignalR `HubException`
/// formatted as `"<ERROR_CODE>: <message>"`.
class HubInvocationException implements Exception {
  HubInvocationException(this.rawMessage)
      : code = _parseCode(rawMessage),
        message = _parseMessage(rawMessage);

  final String rawMessage;
  final String? code;
  final String message;

  static String? _parseCode(String raw) {
    final trimmed = raw.trim();
    // ASP.NET Core SignalR may prefix with:
    // "An unexpected error occurred invoking '...' on the server. HubException: CODE: message"
    var body = trimmed;
    const hubMarker = 'HubException:';
    final hubIdx = body.indexOf(hubMarker);
    if (hubIdx >= 0) {
      body = body.substring(hubIdx + hubMarker.length).trim();
    }
    final colonIdx = body.indexOf(':');
    if (colonIdx > 0) {
      final prefix = body.substring(0, colonIdx).trim();
      if (RegExp(r'^[A-Z][A-Z0-9_]{2,63}$').hasMatch(prefix)) {
        return prefix;
      }
    }
    // Compatibility fallback for unprefixed Arabic CartHub.JoinCartGroup errors.
    if (body.contains('رمز مصادقة العربة غير صالح') ||
        body.contains('غير مسجلة في النظام')) {
      return 'INVALID_CART_TOKEN';
    }
    return null;
  }

  static String _parseMessage(String raw) {
    var body = raw.trim();
    const hubMarker = 'HubException:';
    final hubIdx = body.indexOf(hubMarker);
    if (hubIdx >= 0) {
      body = body.substring(hubIdx + hubMarker.length).trim();
    }
    final code = _parseCode(raw);
    if (code != null) {
      final colonIdx = body.indexOf(':');
      if (colonIdx >= 0 && colonIdx + 1 < body.length) {
        return body.substring(colonIdx + 1).trim();
      }
    }
    return body;
  }

  String get formatted => code != null ? '$code: $message' : message;

  @override
  String toString() => 'HubInvocationException($formatted)';
}

/// Abstract WebSocket text transport so [CartHubClient] can be unit-tested
/// deterministically without real sockets.
abstract class CartHubTransport {
  Stream<String> get incoming;
  Future<void> get done;
  Future<void> send(String data);
  Future<void> close();
}

typedef CartHubTransportFactory = Future<CartHubTransport> Function(Uri uri);

class WebSocketCartHubTransport implements CartHubTransport {
  WebSocketCartHubTransport._(this._socket)
      : _controller = StreamController<String>.broadcast() {
    _sub = _socket.listen(
      (event) {
        if (event is String) {
          _controller.add(event);
        } else if (event is List<int>) {
          _controller.add(utf8.decode(event));
        }
      },
      onError: _controller.addError,
      onDone: () {
        if (!_controller.isClosed) {
          _controller.close();
        }
      },
    );
  }

  final WebSocket _socket;
  final StreamController<String> _controller;
  late final StreamSubscription<dynamic> _sub;

  static Future<CartHubTransport> connect(
    Uri uri, {
    Duration timeout = const Duration(seconds: 5),
  }) async {
    final socket = await WebSocket.connect(uri.toString()).timeout(timeout);
    return WebSocketCartHubTransport._(socket);
  }

  @override
  Stream<String> get incoming => _controller.stream;

  @override
  Future<void> get done => _socket.done;

  @override
  Future<void> send(String data) async {
    _socket.add(data);
  }

  @override
  Future<void> close() async {
    await _sub.cancel();
    await _socket.close();
    if (!_controller.isClosed) {
      await _controller.close();
    }
  }
}

/// Payload for `ConfirmExitChoice(sessionId, request)`.
class ConfirmExitChoicePayload {
  const ConfirmExitChoicePayload({
    required this.eventId,
    required this.movementId,
    required this.sequence,
    required this.deviceBootId,
    required this.pendingMovementId,
    required this.expectedVersion,
    required this.sessionItemIds,
    this.needsStaff = false,
  });

  final String eventId;
  final String movementId;
  final int sequence;
  final String deviceBootId;
  final String pendingMovementId;
  final String expectedVersion;
  final List<String> sessionItemIds;
  final bool needsStaff;

  Map<String, dynamic> toJson() => {
        'eventId': eventId,
        'movementId': movementId,
        'sequence': sequence,
        'deviceBootId': deviceBootId,
        'pendingMovementId': pendingMovementId,
        'expectedVersion': expectedVersion,
        'sessionItemIds': sessionItemIds,
        'needsStaff': needsStaff,
      };
}

/// Payload for `RequestStaff(sessionId, CartAuditCommand)`.
class CartAuditCommandPayload {
  const CartAuditCommandPayload({
    required this.eventId,
    required this.movementId,
    required this.sequence,
    required this.deviceBootId,
    required this.expectedVersion,
    this.auditId,
    this.auditItemId,
    this.reason,
  });

  final String eventId;
  final String movementId;
  final int sequence;
  final String deviceBootId;
  final String expectedVersion;
  final String? auditId;
  final String? auditItemId;
  final String? reason;

  Map<String, dynamic> toJson() => {
        'eventId': eventId,
        'movementId': movementId,
        'sequence': sequence,
        'deviceBootId': deviceBootId,
        'expectedVersion': expectedVersion,
        if (auditId != null) 'auditId': auditId,
        if (auditItemId != null) 'auditItemId': auditItemId,
        if (reason != null) 'reason': reason,
      };
}

/// ASP.NET Core SignalR JSON Hub Protocol client for `/hubs/cart`.
///
/// Features:
/// - `\x1e` framing, SignalR JSON v1 handshake, and keep-alive pings.
/// - Correlated request/response `invoke` with `HubException` code parsing.
/// - Broadcast streams for `SessionUpdated`, `CartUpdated`, and `CheckoutSuccess`.
/// - Automatic reconnect with exponential backoff + automatic `JoinCartGroup` resync.
/// - Periodic `UpdateCartTelemetry` heartbeat scheduled dynamically from `nextReportIntervalSeconds`.
class CartHubClient {
  CartHubClient({
    required String baseUrl,
    SessionStore? sessionStore,
    CartHubTransportFactory? transportFactory,
    Duration invokeTimeout = const Duration(seconds: 6),
    Duration pingInterval = const Duration(seconds: 15),
    this.autoReconnect = true,
    this.swVersion = '1.0.0',
  })  : _baseUrl = baseUrl.endsWith('/')
            ? baseUrl.substring(0, baseUrl.length - 1)
            : baseUrl,
    // ignore: prefer_initializing_formals
        _sessionStore = sessionStore,
        _transportFactory =
            transportFactory ?? WebSocketCartHubTransport.connect,
        // ignore: prefer_initializing_formals
        _invokeTimeout = invokeTimeout,
        // ignore: prefer_initializing_formals
        _pingInterval = pingInterval;

  final String _baseUrl;
  final SessionStore? _sessionStore;
  final CartHubTransportFactory _transportFactory;
  final Duration _invokeTimeout;
  final Duration _pingInterval;
  final bool autoReconnect;
  final String swVersion;

  CartHubTransport? _transport;
  StreamSubscription<String>? _incomingSub;
  Completer<void>? _handshakeCompleter;
  final Map<String, Completer<dynamic>> _pendingInvocations = {};
  final StringBuffer _frameBuffer = StringBuffer();

  Timer? _pingTimer;
  Timer? _telemetryTimer;
  Timer? _reconnectTimer;

  int _nextInvocationId = 1;
  int _reconnectAttempt = 0;
  bool _disposed = false;
  Future<void>? _connectFuture;

  String? _joinedCartId;
  String? _joinedHardwareToken;
  String? _bearerToken;

  CartHubConnectionState _connectionState = CartHubConnectionState.disconnected;

  final _sessionUpdatedCtrl = StreamController<SessionSummary>.broadcast();
  final _cartUpdatedCtrl = StreamController<Map<String, dynamic>>.broadcast();
  final _checkoutSuccessCtrl =
      StreamController<CheckoutSuccessEvent>.broadcast();
  final _connectionStateCtrl =
      StreamController<CartHubConnectionState>.broadcast();

  Stream<SessionSummary> get sessionUpdatedStream =>
      _sessionUpdatedCtrl.stream;
  Stream<Map<String, dynamic>> get cartUpdatedStream =>
      _cartUpdatedCtrl.stream;
  Stream<CheckoutSuccessEvent> get checkoutSuccessStream =>
      _checkoutSuccessCtrl.stream;
  Stream<CartHubConnectionState> get connectionStateStream =>
      _connectionStateCtrl.stream;

  CartHubConnectionState get connectionState => _connectionState;
  bool get isConnected =>
      _connectionState == CartHubConnectionState.connected ||
      _connectionState == CartHubConnectionState.joined;
  bool get isJoined => _connectionState == CartHubConnectionState.joined;
  String? get joinedCartId => _joinedCartId;
  String? get hardwareToken => _joinedHardwareToken;

  Uri buildHubUri({String? bearerToken}) {
    final parsed = Uri.parse(_baseUrl);
    final wsScheme = parsed.scheme == 'https' ? 'wss' : 'ws';
    final basePath = parsed.path.endsWith('/')
        ? parsed.path.substring(0, parsed.path.length - 1)
        : parsed.path;
    final qp = Map<String, String>.from(parsed.queryParameters);
    final token = bearerToken ?? _bearerToken;
    if (token != null && token.isNotEmpty) {
      qp['access_token'] = token;
    }
    return parsed.replace(
      scheme: wsScheme,
      path: '$basePath/hubs/cart',
      queryParameters: qp.isEmpty ? null : qp,
    );
  }

  /// Connects the WebSocket and completes the SignalR JSON v1 handshake.
  Future<void> connect({String? bearerToken}) async {
    if (_disposed) throw StateError('CartHubClient is disposed.');
    if (bearerToken != null) _bearerToken = bearerToken;
    final inFlight = _connectFuture;
    if (inFlight != null) {
      return inFlight;
    }
    if (_transport != null &&
        (_connectionState == CartHubConnectionState.connected ||
            _connectionState == CartHubConnectionState.joined)) {
      return;
    }
    final future = _performConnect();
    _connectFuture = future;
    try {
      await future;
    } finally {
      if (identical(_connectFuture, future)) {
        _connectFuture = null;
      }
    }
  }

  Future<void> _performConnect() async {
    _setConnectionState(CartHubConnectionState.connecting);

    try {
      final uri = buildHubUri(bearerToken: _bearerToken);
      final transport = await _transportFactory(uri);
      if (_disposed) {
        await transport.close();
        throw const NetworkException('SignalR connection closed.');
      }
      _transport = transport;
      _frameBuffer.clear();
      _handshakeCompleter = Completer<void>();

      _incomingSub = transport.incoming.listen(
        _onRawChunk,
        onError: (Object err) => _handleDisconnect(err),
        onDone: () => _handleDisconnect(null),
      );

      // Send SignalR JSON handshake
      await transport.send(
        '${jsonEncode({'protocol': 'json', 'version': 1})}$kSignalRRecordSeparator',
      );
      await _handshakeCompleter!.future.timeout(_invokeTimeout);
      if (_disposed) {
        await _teardownTransport();
        throw const NetworkException('SignalR connection closed.');
      }
      _reconnectAttempt = 0;
      _setConnectionState(CartHubConnectionState.connected);
      _startPingTimer();
    } catch (e) {
      await _teardownTransport();
      _setConnectionState(CartHubConnectionState.disconnected);
      rethrow;
    }
  }

  /// Resolves credentials (configured `hardwareToken` -> persisted `SessionStore`
  /// -> `RegisterCart`), connects, joins the cart group, and starts telemetry.
  ///
  /// When [refreshSession] is `false` (default, used by scans/mutations), skips
  /// re-invoking `JoinCartGroup` if already joined to the resolved `targetCartId`.
  /// When [refreshSession] is `true` (used by session start/lookup/refresh),
  /// invokes `JoinCartGroup` even if already joined so the server returns the
  /// authoritative `SessionSummary?`.
  Future<SessionSummary?> ensureConnectedAndJoined({
    required String cartId,
    String? configuredHardwareToken,
    bool refreshSession = false,
  }) async {
    if (_disposed) return null;

    var targetCartId = cartId;
    var token = configuredHardwareToken?.trim();
    if (token == null || token.isEmpty) {
      final stored = await _sessionStore?.loadProvisionedCredentials();
      if (stored != null) {
        targetCartId = stored.cartId;
        token = stored.hardwareToken;
      } else if (_joinedCartId != null &&
          _joinedHardwareToken != null &&
          _joinedHardwareToken!.isNotEmpty) {
        targetCartId = _joinedCartId!;
        token = _joinedHardwareToken!;
      }
    }

    if (!refreshSession &&
        isJoined &&
        _joinedCartId == targetCartId &&
        token != null &&
        token.isNotEmpty) {
      return null;
    }

    await connect();

    if (token == null || token.isEmpty) {
      // Attempt first-time provisioning via RegisterCart (succeeds only when admin opened gate).
      final reg = await registerCart(swVersion: swVersion);
      targetCartId = reg.cartId;
      token = reg.hardwareToken;
      await _sessionStore?.saveProvisionedCredentials(
        cartId: targetCartId,
        hardwareToken: token,
      );
      if (!refreshSession && isJoined && _joinedCartId == targetCartId) {
        return null;
      }
    }

    final activeSession = await joinCartGroup(targetCartId, token);
    return activeSession;
  }

  // -------------------------------------------------------------------------
  // Typed CartHub Invocations (Spec Section 5.2)
  // -------------------------------------------------------------------------

  Future<CartRegistrationResponse> registerCart({String? swVersion}) async {
    final result = await invoke<Map<String, dynamic>>(
      'RegisterCart',
      [
        {'swVersion': swVersion ?? this.swVersion},
      ],
    );
    return CartRegistrationResponse.fromJson(result ?? const {});
  }

  Future<SessionSummary?> joinCartGroup(
    String cartId,
    String? hardwareToken,
  ) async {
    final result = await invoke<dynamic>(
      'JoinCartGroup',
      [cartId, hardwareToken],
    );
    _joinedCartId = cartId;
    _joinedHardwareToken = hardwareToken;
    _setConnectionState(CartHubConnectionState.joined);
    _scheduleTelemetryHeartbeat(const Duration(seconds: 1));
    if (result is Map<String, dynamic>) {
      final summary = SessionSummary.fromJson(result);
      _sessionUpdatedCtrl.add(summary);
      return summary;
    }
    return null;
  }

  Future<void> leaveCartGroup(String cartId) async {
    _telemetryTimer?.cancel();
    _joinedCartId = null;
    _joinedHardwareToken = null;
    if (isConnected) {
      await invoke<dynamic>('LeaveCartGroup', [cartId]);
      _setConnectionState(CartHubConnectionState.connected);
    }
  }

  Future<SessionSummary> startSession({String? nfcUid}) async {
    final result = await invoke<Map<String, dynamic>>(
      'StartSession',
      [
        {
          if (nfcUid != null && nfcUid.trim().isNotEmpty)
            'nfcUid': nfcUid.trim(),
        },
      ],
    );
    if (result == null) {
      throw const ServerException('Empty StartSession response from hub.');
    }
    return SessionSummary.fromJson(result);
  }

  Future<CartMovementResult> reportCartMovement(
    String sessionId,
    CartMovementRequest request,
  ) async {
    final result = await invoke<Map<String, dynamic>>(
      'ReportCartMovement',
      [sessionId, request.toJson()],
    );
    if (result == null) {
      throw const ServerException('Empty ReportCartMovement response from hub.');
    }
    return CartMovementResult.fromJson(result);
  }

  Future<CartMovementResult> confirmExitChoice(
    String sessionId,
    ConfirmExitChoicePayload request,
  ) async {
    final result = await invoke<Map<String, dynamic>>(
      'ConfirmExitChoice',
      [sessionId, request.toJson()],
    );
    if (result == null) {
      throw const ServerException('Empty ConfirmExitChoice response from hub.');
    }
    return CartMovementResult.fromJson(result);
  }

  Future<SessionSummary> removeSessionItem(
    String sessionId,
    String itemId,
  ) async {
    final result = await invoke<Map<String, dynamic>>(
      'RemoveSessionItem',
      [sessionId, itemId],
    );
    if (result == null) {
      throw const ServerException('Empty RemoveSessionItem response from hub.');
    }
    return SessionSummary.fromJson(result);
  }

  Future<SessionSummary> cancelItemRemoval(
    String sessionId,
    String itemId,
  ) async {
    final result = await invoke<Map<String, dynamic>>(
      'CancelItemRemoval',
      [sessionId, itemId],
    );
    if (result == null) {
      throw const ServerException('Empty CancelItemRemoval response from hub.');
    }
    return SessionSummary.fromJson(result);
  }

  Future<CartMovementResult> requestStaff(
    String sessionId,
    CartAuditCommandPayload request,
  ) async {
    final result = await invoke<Map<String, dynamic>>(
      'RequestStaff',
      [sessionId, request.toJson()],
    );
    if (result == null) {
      throw const ServerException('Empty RequestStaff response from hub.');
    }
    return CartMovementResult.fromJson(result);
  }

  Future<CartTelemetryResponse> updateCartTelemetry({
    int? batteryPct,
    String? swVersion,
    int? status,
  }) async {
    final result = await invoke<Map<String, dynamic>>(
      'UpdateCartTelemetry',
      [
        {
          'batteryPct': ?batteryPct,
          'swVersion': swVersion ?? this.swVersion,
          'status': ?status,
        },
      ],
    );
    if (result == null) {
      throw const ServerException('Empty UpdateCartTelemetry response from hub.');
    }
    final telemetry = CartTelemetryResponse.fromJson(result);
    _scheduleTelemetryHeartbeat(
      Duration(seconds: telemetry.nextReportIntervalSeconds.clamp(5, 300)),
    );
    return telemetry;
  }

  Future<SessionSummary> closeSession(String sessionId) async {
    final result = await invoke<Map<String, dynamic>>(
      'CloseSession',
      [sessionId],
    );
    if (result == null) {
      throw const ServerException('Empty CloseSession response from hub.');
    }
    return SessionSummary.fromJson(result);
  }

  Future<AvailablePaymentMethods> getPaymentMethods(String sessionId) async {
    final result = await invoke<Map<String, dynamic>>(
      'GetPaymentMethods',
      [sessionId],
    );
    if (result == null) {
      throw const ServerException('Empty GetPaymentMethods response from hub.');
    }
    return AvailablePaymentMethods.fromJson(result);
  }

  Future<PaymentInitiationResponse> initiatePayment(
    String sessionId, {
    required String paymentMethodCode,
    String? idempotencyKey,
    String? returnUrl,
  }) async {
    final result = await invoke<Map<String, dynamic>>(
      'InitiatePayment',
      [
        sessionId,
        {
          'paymentMethodCode': paymentMethodCode,
          'idempotencyKey': ?idempotencyKey,
          'returnUrl': ?returnUrl,
        },
      ],
    );
    if (result == null) {
      throw const ServerException('Empty InitiatePayment response from hub.');
    }
    return PaymentInitiationResponse.fromJson(result);
  }

  Future<PaymentTransaction> submitTransferProof(
    String sessionId,
    String paymentId, {
    String? senderIdentifier,
    String? senderReference,
  }) async {
    final result = await invoke<Map<String, dynamic>>(
      'SubmitTransferProof',
      [
        sessionId,
        paymentId,
        {
          'senderIdentifier': ?senderIdentifier,
          'senderReference': ?senderReference,
        },
      ],
    );
    if (result == null) {
      throw const ServerException('Empty SubmitTransferProof response from hub.');
    }
    return PaymentTransaction.fromJson(result);
  }

  Future<PaymentTransaction> cancelPayment(
    String sessionId,
    String paymentId,
  ) async {
    final result = await invoke<Map<String, dynamic>>(
      'CancelPayment',
      [sessionId, paymentId],
    );
    if (result == null) {
      throw const ServerException('Empty CancelPayment response from hub.');
    }
    return PaymentTransaction.fromJson(result);
  }

  Future<PaymentTransaction?> getSessionPayment(String sessionId) async {
    final result = await invoke<dynamic>(
      'GetSessionPayment',
      [sessionId],
    );
    if (result is Map<String, dynamic>) {
      return PaymentTransaction.fromJson(result);
    }
    return null;
  }

  Future<SessionClaimCode> createSessionClaimCode(String sessionId) async {
    final result = await invoke<Map<String, dynamic>>(
      'CreateSessionClaimCode',
      [sessionId],
    );
    if (result == null) {
      throw const ServerException(
          'Empty CreateSessionClaimCode response from hub.');
    }
    return SessionClaimCode.fromJson(result);
  }

  Future<SessionSummary> attachCustomer(
    String sessionId,
    String nfcUid,
  ) async {
    final result = await invoke<Map<String, dynamic>>(
      'AttachCustomer',
      [sessionId, nfcUid],
    );
    if (result == null) {
      throw const ServerException('Empty AttachCustomer response from hub.');
    }
    return SessionSummary.fromJson(result);
  }

  // -------------------------------------------------------------------------
  // SignalR JSON Hub Protocol Mechanics
  // -------------------------------------------------------------------------

  Future<T?> invoke<T>(String target, List<Object?> arguments) async {
    final transport = _transport;
    if (transport == null ||
        _connectionState == CartHubConnectionState.disconnected) {
      throw const NetworkException('SignalR hub is not connected.');
    }

    final invocationId = (_nextInvocationId++).toString();
    final completer = Completer<dynamic>();
    _pendingInvocations[invocationId] = completer;

    final payload = jsonEncode({
      'type': 1,
      'invocationId': invocationId,
      'target': target,
      'arguments': arguments,
    });

    try {
      await transport.send('$payload$kSignalRRecordSeparator');
      final res = await completer.future.timeout(
        _invokeTimeout,
        onTimeout: () {
          _pendingInvocations.remove(invocationId);
          throw NetworkException('SignalR invocation $target timed out.');
        },
      );
      if (res == null) return null;
      return res as T;
    } catch (e) {
      _pendingInvocations.remove(invocationId);
      rethrow;
    }
  }

  void _onRawChunk(String chunk) {
    _frameBuffer.write(chunk);
    final raw = _frameBuffer.toString();
    final parts = raw.split(kSignalRRecordSeparator);

    // Last part is either empty (chunk ended on \x1e) or an incomplete partial frame.
    _frameBuffer.clear();
    if (parts.isNotEmpty) {
      _frameBuffer.write(parts.last);
    }

    for (var i = 0; i < parts.length - 1; i++) {
      final frame = parts[i].trim();
      if (frame.isEmpty) continue;
      _handleFrame(frame);
    }
  }

  void _handleFrame(String frame) {
    final dynamic decoded;
    try {
      decoded = jsonDecode(frame);
    } catch (_) {
      return;
    }
    if (decoded is! Map<String, dynamic>) return;

    // Handshake response has no 'type' field: `{}` or `{"error":"..."}`
    if (!decoded.containsKey('type') &&
        _handshakeCompleter != null &&
        !_handshakeCompleter!.isCompleted) {
      final err = decoded['error']?.toString();
      if (err != null && err.isNotEmpty) {
        _handshakeCompleter!.completeError(HubInvocationException(err));
      } else {
        _handshakeCompleter!.complete();
      }
      return;
    }

    final type = decoded['type'];
    switch (type) {
      case 1: // Server-to-client Invocation
        final target = decoded['target']?.toString() ?? '';
        final args = (decoded['arguments'] as List?) ?? const [];
        _dispatchServerEvent(target, args);
        break;
      case 3: // Completion
        final invocationId = decoded['invocationId']?.toString();
        if (invocationId == null) break;
        final completer = _pendingInvocations.remove(invocationId);
        if (completer == null || completer.isCompleted) break;
        final err = decoded['error']?.toString();
        if (err != null && err.isNotEmpty) {
          completer.completeError(HubInvocationException(err));
        } else {
          completer.complete(decoded['result']);
        }
        break;
      case 6: // Ping
        // Reply with keep-alive ping if needed; server accepts either passive or active ping.
        break;
      case 7: // Close
        final err = decoded['error']?.toString();
        _handleDisconnect(
          err != null && err.isNotEmpty ? HubInvocationException(err) : null,
        );
        break;
    }
  }

  void _dispatchServerEvent(String target, List<dynamic> args) {
    if (args.isEmpty) return;
    final first = args.first;
    switch (target) {
      case 'SessionUpdated':
        if (first is Map<String, dynamic> && !_sessionUpdatedCtrl.isClosed) {
          _sessionUpdatedCtrl.add(SessionSummary.fromJson(first));
        }
        break;
      case 'CartUpdated':
        if (first is Map<String, dynamic> && !_cartUpdatedCtrl.isClosed) {
          _cartUpdatedCtrl.add(first);
        }
        break;
      case 'CheckoutSuccess':
        if (first is Map<String, dynamic> && !_checkoutSuccessCtrl.isClosed) {
          _checkoutSuccessCtrl.add(CheckoutSuccessEvent.fromJson(first));
        }
        break;
    }
  }

  void _startPingTimer() {
    _pingTimer?.cancel();
    _pingTimer = Timer.periodic(_pingInterval, (_) {
      final t = _transport;
      if (t == null || _connectionState == CartHubConnectionState.disconnected) {
        return;
      }
      t.send('{"type":6}$kSignalRRecordSeparator').catchError((_) {});
    });
  }

  void _scheduleTelemetryHeartbeat(Duration delay) {
    _telemetryTimer?.cancel();
    if (_disposed || _joinedCartId == null) return;
    _telemetryTimer = Timer(delay, () async {
      if (_disposed || !isJoined) return;
      try {
        await updateCartTelemetry(swVersion: swVersion);
      } catch (_) {
        // Retry telemetry on next interval if transient failure occurs.
        _scheduleTelemetryHeartbeat(const Duration(seconds: 30));
      }
    });
  }

  void _failPendingCalls(Object error) {
    final handshake = _handshakeCompleter;
    _handshakeCompleter = null;
    if (handshake != null && !handshake.isCompleted) {
      handshake.completeError(error);
    }

    if (_pendingInvocations.isEmpty) return;
    final pending = Map<String, Completer<dynamic>>.from(_pendingInvocations);
    _pendingInvocations.clear();
    for (final c in pending.values) {
      if (!c.isCompleted) {
        c.completeError(error);
      }
    }
  }

  void _handleDisconnect(Object? error) {
    if (_connectionState == CartHubConnectionState.disconnected) return;
    _pingTimer?.cancel();
    _telemetryTimer?.cancel();
    _teardownTransport();

    if (_handshakeCompleter != null && !_handshakeCompleter!.isCompleted) {
      _handshakeCompleter!.completeError(
        error ?? const NetworkException('SignalR handshake aborted.'),
      );
      _handshakeCompleter = null;
    }

    _failPendingCalls(
      error ?? const NetworkException('SignalR connection closed.'),
    );

    _setConnectionState(CartHubConnectionState.disconnected);

    if (!_disposed &&
        autoReconnect &&
        _joinedCartId != null &&
        _joinedHardwareToken != null) {
      _scheduleReconnect();
    }
  }

  void _scheduleReconnect() {
    _reconnectTimer?.cancel();
    final backoffSeconds = (1 << _reconnectAttempt.clamp(0, 4)).clamp(1, 30);
    _reconnectAttempt++;
    _reconnectTimer = Timer(Duration(seconds: backoffSeconds), () async {
      if (_disposed) return;
      final cartId = _joinedCartId;
      final token = _joinedHardwareToken;
      if (cartId == null || token == null) return;
      try {
        await connect();
        await joinCartGroup(cartId, token);
      } catch (_) {
        if (!_disposed && autoReconnect) {
          _scheduleReconnect();
        }
      }
    });
  }

  Future<void> _teardownTransport() async {
    final sub = _incomingSub;
    _incomingSub = null;
    await sub?.cancel();
    final t = _transport;
    _transport = null;
    if (t != null) {
      try {
        await t.close();
      } catch (_) {}
    }
  }

  void _setConnectionState(CartHubConnectionState next) {
    if (_connectionState == next) return;
    _connectionState = next;
    if (!_connectionStateCtrl.isClosed) {
      _connectionStateCtrl.add(next);
    }
  }

  Future<void> disconnect() async {
    _reconnectTimer?.cancel();
    _pingTimer?.cancel();
    _telemetryTimer?.cancel();
    _joinedCartId = null;
    _joinedHardwareToken = null;
    _failPendingCalls(const NetworkException('SignalR connection closed.'));
    await _teardownTransport();
    _setConnectionState(CartHubConnectionState.disconnected);
  }

  Future<void> dispose() async {
    if (_disposed) return;
    _disposed = true;
    await disconnect();
    await _sessionUpdatedCtrl.close();
    await _cartUpdatedCtrl.close();
    await _checkoutSuccessCtrl.close();
    await _connectionStateCtrl.close();
  }
}
