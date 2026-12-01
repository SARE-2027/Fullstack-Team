import 'dart:math';

import '../../../../core/api/api_client.dart';
import '../../../../core/api/api_error.dart';
import '../../../../core/api/cart_hub_client.dart';
import '../../../../core/config/kiosk_config.dart';
import '../../../../core/error/either.dart';
import '../../../../core/error/exceptions.dart';
import '../../../../core/error/failures.dart';
import '../../../../core/storage/session_store.dart';
import '../../../cart/data/repositories/local_smart_cart_engine.dart';
import '../models/session_models.dart';

class SessionRepository {
  SessionRepository(
    this._api, [
    LocalSmartCartEngine? localEngine,
    CartHubClient? hubClient,
    KioskConfig? config,
    SessionStore? store,
  ])  : _localEngine = localEngine ?? LocalSmartCartEngine(),
        _hub = hubClient,
        _config = config,
        _store = store;

  final ApiClient _api;
  final LocalSmartCartEngine _localEngine;
  final CartHubClient? _hub;
  final KioskConfig? _config;
  final SessionStore? _store;

  LocalSmartCartEngine get localEngine => _localEngine;
  CartHubClient? get hubClient => _hub;

  Future<Result<SessionSummary>> startSession({
    required String cartId,
    String? nfcUid,
    bool allowOfflineFallback = true,
  }) async {
    if (_hub != null) {
      try {
        final joinedSession = await _hub.ensureConnectedAndJoined(
          cartId: cartId,
          configuredHardwareToken: _config?.hardwareToken,
          refreshSession: true,
        );
        if (joinedSession != null && joinedSession.isOpen) {
          final hasNfc = nfcUid != null && nfcUid.trim().isNotEmpty;
          final memberMismatch = hasNfc != joinedSession.isMember;
          if (joinedSession.items.isNotEmpty || memberMismatch) {
            await _hub.closeSession(joinedSession.sessionId);
          } else {
            _localEngine.cacheSession(joinedSession);
            return Right(joinedSession);
          }
        }
        final started = await _hub.startSession(nfcUid: nfcUid);
        _localEngine.cacheSession(started);
        return Right(started);
      } on HubInvocationException catch (e) {
        if (allowOfflineFallback &&
            (e.code == 'REGISTRATION_CLOSED' ||
                e.code == 'INVALID_CART_TOKEN' ||
                e.code == 'CART_NOT_JOINED')) {
          return Right(
            _localEngine.startSession(cartId: cartId, nfcUid: nfcUid),
          );
        }
        return Left(ServerFailure(e.formatted));
      } on Exception catch (e) {
        if (allowOfflineFallback) {
          return Right(
            _localEngine.startSession(cartId: cartId, nfcUid: nfcUid),
          );
        }
        if (e is NetworkException) return Left(NetworkFailure(e.message));
        return Left(UnknownFailure(e.toString()));
      }
    }

    // Legacy unit-test HTTP client path (strictly /api/v1 routes).
    try {
      return await _tryStartRemoteSession(cartId: cartId, nfcUid: nfcUid);
    } on ApiException catch (e) {
      if (e.statusCode == 409) {
        final active = await getActiveByCart(cartId);
        if (active.isRight) {
          final existing = active.rightOrNull!;
          final memberMismatch =
              (nfcUid != null && nfcUid.trim().isNotEmpty) != existing.isMember;
          if (existing.items.isNotEmpty || memberMismatch) {
            await closeSession(existing.sessionId, reason: 'abandoned');
            try {
              return await _tryStartRemoteSession(
                cartId: cartId,
                nfcUid: nfcUid,
              );
            } on Exception catch (_) {}
          }
          return Right(_enrichMemberIfNeeded(existing, nfcUid));
        }
      }

      if (allowOfflineFallback) {
        return Right(_localEngine.startSession(cartId: cartId, nfcUid: nfcUid));
      }
      return Left(_mapApiException(e));
    } on Exception catch (e) {
      if (allowOfflineFallback) {
        return Right(_localEngine.startSession(cartId: cartId, nfcUid: nfcUid));
      }
      if (e is NetworkException) return Left(NetworkFailure(e.message));
      return Left(UnknownFailure(e.toString()));
    }
  }

  SessionSummary _enrichMemberIfNeeded(SessionSummary summary, String? nfcUid) {
    if (nfcUid == null || nfcUid.trim().isEmpty) return summary;
    final member = LocalSmartCartEngine.resolveMember(nfcUid);
    final enriched = summary.copyWith(
      userId: summary.userId ?? member.userId,
      userName: (summary.userName == null || summary.userName!.isEmpty)
          ? member.nameEn
          : summary.userName,
      nfcUid: summary.nfcUid ?? member.nfcUid,
    );
    _localEngine.cacheSession(enriched);
    return enriched;
  }

  Future<Result<SessionSummary>> _tryStartRemoteSession({
    required String cartId,
    String? nfcUid,
  }) async {
    final body = {
      'cartId': cartId,
      if (nfcUid != null && nfcUid.trim().isNotEmpty) 'nfcUid': nfcUid.trim(),
    };
    final json = await _api.post('/api/v1/sessions', body: body);
    if (json == null) throw const ServerException('Empty response from server');
    final summary = _enrichMemberIfNeeded(SessionSummary.fromJson(json), nfcUid);
    _localEngine.cacheSession(summary);
    return Right(summary);
  }

  Future<Result<SessionSummary>> getSession(String sessionId) async {
    final cached = _localEngine.getSession(sessionId);
    if (cached != null && cached.isOfflineMode) {
      return Right(cached);
    }

    if (_hub != null) {
      try {
        final cartId = cached?.cartId ?? _config?.cartId ?? 'CART-01';
        final active = await _hub.ensureConnectedAndJoined(
          cartId: cartId,
          configuredHardwareToken: _config?.hardwareToken,
          refreshSession: true,
        );
        if (active != null && active.sessionId == sessionId) {
          _localEngine.cacheSession(active);
          return Right(active);
        }
        if (cached != null) return Right(cached);
        return const Left(ServerFailure('Session not found.'));
      } on HubInvocationException catch (e) {
        if (cached != null) return Right(cached);
        return Left(ServerFailure(e.formatted));
      } on Exception catch (e) {
        if (cached != null) return Right(cached);
        if (e is NetworkException) return Left(NetworkFailure(e.message));
        return Left(UnknownFailure(e.toString()));
      }
    }

    try {
      final json = await _api.get('/api/v1/sessions/$sessionId');
      if (json == null) throw const ServerException('Session not found');
      final summary = SessionSummary.fromJson(json);
      _localEngine.cacheSession(summary);
      return Right(summary);
    } on ApiException catch (e) {
      if (cached != null) return Right(cached);
      return Left(_mapApiException(e));
    } on Exception catch (e) {
      if (cached != null) return Right(cached);
      if (e is NetworkException) return Left(NetworkFailure(e.message));
      return Left(UnknownFailure(e.toString()));
    }
  }

  Future<Result<SessionSummary>> getActiveByCart(String cartId) async {
    if (_hub != null) {
      try {
        final active = await _hub.ensureConnectedAndJoined(
          cartId: cartId,
          configuredHardwareToken: _config?.hardwareToken,
          refreshSession: true,
        );
        if (active == null) {
          return const Left(ServerFailure('No active session'));
        }
        _localEngine.cacheSession(active);
        return Right(active);
      } on HubInvocationException catch (e) {
        return Left(ServerFailure(e.formatted));
      } on Exception catch (e) {
        if (e is NetworkException) return Left(NetworkFailure(e.message));
        return Left(UnknownFailure(e.toString()));
      }
    }

    try {
      final json = await _api.get('/api/v1/carts/$cartId/session');
      if (json == null) throw const ServerException('No active session');
      final summary = SessionSummary.fromJson(json);
      _localEngine.cacheSession(summary);
      return Right(summary);
    } on ApiException catch (e) {
      return Left(_mapApiException(e));
    } on Exception catch (e) {
      if (e is NetworkException) return Left(NetworkFailure(e.message));
      return Left(UnknownFailure(e.toString()));
    }
  }

  Future<Result<SessionSummary>> closeSession(
    String sessionId, {
    String reason = 'abandoned',
  }) async {
    final cached = _localEngine.getSession(sessionId);
    if (cached != null && cached.isOfflineMode) {
      final closed = _localEngine.closeSession(sessionId, reason: reason);
      if (closed != null) return Right(closed);
    }

    if (_hub != null && _hub.isJoined) {
      try {
        final summary = await _hub.closeSession(sessionId);
        _localEngine.cacheSession(summary);
        return Right(summary);
      } on HubInvocationException catch (e) {
        return Left(ServerFailure(e.formatted));
      } on Exception catch (e) {
        final localClosed = _localEngine.closeSession(sessionId, reason: reason);
        if (localClosed != null) return Right(localClosed);
        if (e is NetworkException) return Left(NetworkFailure(e.message));
        return Left(UnknownFailure(e.toString()));
      }
    }

    try {
      // Backend CloseReason enum: 0=StaffClosed, 1=Abandoned, 2=Paid
      final wireReason = reason == 'paid'
          ? 2
          : (reason == 'staff_closed' ? 0 : 1);
      final json = await _api.post(
        '/api/v1/sessions/$sessionId/close',
        body: {'reason': wireReason},
      );
      if (json == null) throw const ServerException('Failed to close session');
      final summary = SessionSummary.fromJson(json);
      _localEngine.cacheSession(summary);
      return Right(summary);
    } on ApiException catch (e) {
      final localClosed = _localEngine.closeSession(sessionId, reason: reason);
      if (localClosed != null) return Right(localClosed);
      return Left(_mapApiException(e));
    } on Exception catch (e) {
      final localClosed = _localEngine.closeSession(sessionId, reason: reason);
      if (localClosed != null) return Right(localClosed);
      if (e is NetworkException) return Left(NetworkFailure(e.message));
      return Left(UnknownFailure(e.toString()));
    }
  }

  Future<Result<SessionSummary>> attachCustomer(
    String sessionId,
    String nfcUid,
  ) async {
    final cached = _localEngine.getSession(sessionId);
    if (cached != null && cached.isOfflineMode) {
      final updated = _localEngine.attachCustomer(
        sessionId: sessionId,
        nfcUid: nfcUid,
      );
      if (updated != null) return Right(updated);
      return const Left(ServerFailure('Active session not found.'));
    }

    if (_hub != null && _hub.isJoined) {
      try {
        final updated = await _hub.attachCustomer(sessionId, nfcUid.trim());
        _localEngine.cacheSession(updated);
        return Right(updated);
      } on HubInvocationException catch (e) {
        return Left(ServerFailure(e.formatted));
      } on Exception catch (e) {
        if (e is NetworkException) return Left(NetworkFailure(e.message));
        return Left(UnknownFailure(e.toString()));
      }
    }
    return const Left(NetworkFailure('SignalR hub is not connected.'));
  }

  Future<Result<SessionClaimCode>> createSessionClaimCode(
    String sessionId,
  ) async {
    final cached = _localEngine.getSession(sessionId);
    if (cached != null && cached.isOfflineMode) {
      final code =
          'OFFLINE-${(100000 + Random.secure().nextInt(900000))}';
      return Right(SessionClaimCode(
        sessionId: sessionId,
        cartId: cached.cartId,
        claimCode: code,
        expiresAtUtc: DateTime.now().toUtc().add(const Duration(minutes: 5)),
      ));
    }
    if (_hub != null && _hub.isJoined) {
      try {
        final claim = await _hub.createSessionClaimCode(sessionId);
        return Right(claim);
      } on HubInvocationException catch (e) {
        return Left(ServerFailure(e.formatted));
      } on Exception catch (e) {
        if (e is NetworkException) return Left(NetworkFailure(e.message));
        return Left(UnknownFailure(e.toString()));
      }
    }
    return const Left(NetworkFailure('SignalR hub is not connected.'));
  }

  Future<void> persistSnapshot(SessionSummary summary) async {
    final store = _store;
    if (store == null) return;
    await store.saveSession(
      sessionId: summary.sessionId,
      cartId: summary.cartId,
      updatedAtTicks: summary.version,
      snapshotJson: summary.toJson(),
    );
  }

  Failure _mapApiException(ApiException e) {
    final code = e.error.code;
    if (code != null && code.isNotEmpty) {
      return ServerFailure('$code: ${e.error.displayMessage}');
    }
    return ServerFailure(e.error.displayMessage);
  }
}
