import 'dart:async';

import 'package:flutter_bloc/flutter_bloc.dart';

import '../../../../core/storage/session_store.dart';
import '../../data/models/session_models.dart';
import '../../data/repositories/session_repository.dart';
import 'session_state.dart';

class SessionCubit extends Cubit<SessionState> {
  SessionCubit(this._repo, this._store) : super(const SessionState()) {
    final hub = _repo.hubClient;
    if (hub != null) {
      _sessionUpdatedSub = hub.sessionUpdatedStream.listen(_onRemoteSessionUpdated);
      _checkoutSuccessSub = hub.checkoutSuccessStream.listen(_onCheckoutSuccess);
    }
  }

  final SessionRepository _repo;
  final SessionStore _store;

  StreamSubscription<SessionSummary>? _sessionUpdatedSub;
  StreamSubscription<CheckoutSuccessEvent>? _checkoutSuccessSub;
  bool _busy = false;

  void _onRemoteSessionUpdated(SessionSummary incoming) {
    if (isClosed) return;
    final current = state.session;
    if (current != null) {
      if (current.sessionId != incoming.sessionId) {
        // Ignore stale updates from a prior session unless we're idle
        return;
      }
      final isNewer =
          SessionSummary.isNewerVersion(incoming.version, current.version);
      final statusChanged = incoming.status != current.status;
      if (!isNewer && !statusChanged) {
        return;
      }
    } else if (!incoming.isOpen) {
      return;
    }

    _repo.localEngine.cacheSession(incoming);
    emit(state.copyWith(
      session: incoming,
      status: SessionStatusKind.loaded,
      clearError: true,
    ));
    if (incoming.isOpen) {
      _persistSession(incoming);
    } else {
      _store.clearSession();
    }
  }

  void _onCheckoutSuccess(CheckoutSuccessEvent event) {
    if (isClosed) return;
    final current = state.session;
    if (current != null && current.sessionId != event.sessionId) return;
    final payMethod = current?.lastPayment?.paymentMethodCode ??
        current?.activePayment?.paymentMethodCode ??
        'online';
    final checkout = CheckoutResult(
      sessionId: event.sessionId,
      cartId: event.cartId,
      totalPaidMinor: event.totalPaidMinor,
      receiptHash: event.receiptHash,
      closedAt: event.timestamp,
      itemsCount: current?.itemsCount ?? 0,
      paymentMethod: payMethod,
    );
    emit(state.copyWith(checkout: checkout));
  }

  Future<void> _persistSession(SessionSummary summary) {
    return _store.saveSession(
      sessionId: summary.sessionId,
      cartId: summary.cartId,
      updatedAtTicks: summary.version,
      snapshotJson: summary.toJson(),
    );
  }

  Future<bool> startGuestSession(
    String cartId, {
    bool allowOfflineFallback = true,
  }) async {
    return _startSession(
      cartId: cartId,
      allowOfflineFallback: allowOfflineFallback,
    );
  }

  Future<bool> startMemberSession(
    String cartId,
    String nfcUid, {
    bool allowOfflineFallback = true,
  }) async {
    return _startSession(
      cartId: cartId,
      nfcUid: nfcUid,
      allowOfflineFallback: allowOfflineFallback,
    );
  }

  Future<bool> _startSession({
    required String cartId,
    String? nfcUid,
    bool allowOfflineFallback = true,
  }) async {
    if (_busy) return false;
    if (cartId.isEmpty) {
      emit(state.copyWith(
        status: SessionStatusKind.failure,
        error: 'Invalid cart identifier',
      ));
      return false;
    }
    _busy = true;
    emit(state.copyWith(status: SessionStatusKind.loading, clearError: true));
    final result = await _repo.startSession(
      cartId: cartId,
      nfcUid: nfcUid,
      allowOfflineFallback: allowOfflineFallback,
    );
    final ok = result.fold(
      (failure) {
        if (!isClosed) {
          emit(state.copyWith(
            status: SessionStatusKind.failure,
            error: failure.message,
          ));
        }
        return false;
      },
      (summary) {
        if (isClosed) return true;
        emit(SessionState(session: summary, status: SessionStatusKind.loaded));
        _persistSession(summary);
        return true;
      },
    );
    _busy = false;
    return ok;
  }

  Future<void> refresh() async {
    if (_busy) return;
    final sid = state.session?.sessionId;
    if (sid == null || sid.isEmpty) return;
    _busy = true;
    emit(state.copyWith(status: SessionStatusKind.loading, clearError: true));
    final result = await _repo.getSession(sid);
    if (isClosed) {
      _busy = false;
      return;
    }
    result.fold(
      (f) => emit(
        state.copyWith(status: SessionStatusKind.failure, error: f.message),
      ),
      (s) {
        emit(state.copyWith(
          session: s,
          status: SessionStatusKind.loaded,
          clearError: true,
        ));
        _persistSession(s);
      },
    );
    _busy = false;
  }

  Future<void> loadPersisted() async {
    final loaded = await _store.loadSession();
    final snapshotMap = await _store.loadSnapshot();
    SessionSummary? snapshot;
    if (snapshotMap != null) {
      try {
        final parsed = SessionSummary.fromJson(snapshotMap);
        if (parsed.sessionId.isNotEmpty) {
          snapshot = parsed;
        }
      } catch (_) {}
    }

    if (loaded == null && snapshot == null) return;

    // Offline snapshot recovery: restore directly without wiping on network failure.
    if (snapshot != null && snapshot.isOfflineMode) {
      if (snapshot.isOpen) {
        _repo.localEngine.cacheSession(snapshot);
        if (!isClosed) {
          emit(SessionState(session: snapshot, status: SessionStatusKind.loaded));
        }
      } else {
        await _store.clearSession();
      }
      return;
    }

    final targetSessionId = loaded?.sessionId ?? snapshot!.sessionId;
    final result = await _repo.getSession(targetSessionId);
    if (isClosed) return;
    result.fold(
      (_) {
        // Only restore snapshot if we have a valid open snapshot; otherwise clear stale store.
        if (snapshot != null && snapshot.isOpen) {
          _repo.localEngine.cacheSession(snapshot);
          emit(SessionState(session: snapshot, status: SessionStatusKind.loaded));
        } else {
          _store.clearSession();
        }
      },
      (s) {
        if (s.status == SessionStatusX.open) {
          emit(SessionState(session: s, status: SessionStatusKind.loaded));
          _persistSession(s);
        } else {
          _store.clearSession();
        }
      },
    );
  }

  Future<bool> closeSession({String reason = 'abandoned'}) async {
    if (_busy) return false;
    final sid = state.session?.sessionId;
    if (sid == null || sid.isEmpty) return false;
    _busy = true;
    emit(state.copyWith(status: SessionStatusKind.loading, clearError: true));
    final result = await _repo.closeSession(sid, reason: reason);
    final ok = result.fold(
      (f) {
        if (!isClosed) {
          emit(state.copyWith(
            status: SessionStatusKind.failure,
            error: f.message,
          ));
        }
        return false;
      },
      (s) {
        _store.clearSession();
        if (!isClosed) emit(const SessionState());
        return true;
      },
    );
    _busy = false;
    return ok;
  }

  Future<bool> attachCustomer(String nfcUid) async {
    final sid = state.session?.sessionId;
    if (sid == null || sid.isEmpty || nfcUid.trim().isEmpty) return false;
    final result = await _repo.attachCustomer(sid, nfcUid.trim());
    if (isClosed) return false;
    return result.fold(
      (f) {
        emit(state.copyWith(error: f.message));
        return false;
      },
      (updated) {
        setSession(updated);
        return true;
      },
    );
  }

  Future<SessionClaimCode?> createClaimCode() async {
    final sid = state.session?.sessionId;
    if (sid == null || sid.isEmpty) return null;
    final result = await _repo.createSessionClaimCode(sid);
    return result.fold(
      (f) {
        if (!isClosed) emit(state.copyWith(error: f.message));
        return null;
      },
      (code) => code,
    );
  }

  void setSession(SessionSummary s) {
    if (isClosed) return;
    _repo.localEngine.cacheSession(s);
    emit(state.copyWith(
      session: s,
      status: SessionStatusKind.loaded,
      clearError: true,
    ));
    if (s.isOpen) {
      _persistSession(s);
    }
  }

  void setCheckout(CheckoutResult c) {
    if (isClosed) return;
    emit(state.copyWith(checkout: c));
  }

  void clearError() {
    if (isClosed) return;
    emit(state.copyWith(
      clearError: true,
      status: state.session != null
          ? SessionStatusKind.loaded
          : SessionStatusKind.idle,
    ));
  }

  Future<void> reset() async {
    await _store.clearSession();
    if (!isClosed) emit(const SessionState());
  }

  Future<void> hydrate(String sessionId) async {
    if (_busy) return;
    if (sessionId.isEmpty) return;
    if (state.session?.sessionId == sessionId) return;
    _busy = true;
    emit(state.copyWith(status: SessionStatusKind.loading, clearError: true));
    final result = await _repo.getSession(sessionId);
    if (isClosed) {
      _busy = false;
      return;
    }
    result.fold(
      (f) => emit(
        state.copyWith(status: SessionStatusKind.failure, error: f.message),
      ),
      (s) {
        emit(SessionState(session: s, status: SessionStatusKind.loaded));
        _persistSession(s);
      },
    );
    _busy = false;
  }

  @override
  Future<void> close() async {
    _busy = false;
    await _sessionUpdatedSub?.cancel();
    await _checkoutSuccessSub?.cancel();
    return super.close();
  }
}
