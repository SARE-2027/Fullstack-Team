import 'dart:async';

import 'package:flutter_bloc/flutter_bloc.dart';
import '../../../session/data/models/session_models.dart';
import '../../../session/presentation/cubit/session_cubit.dart';
import '../../../session/presentation/cubit/session_state.dart';
import '../../data/repositories/cart_repository.dart';
import 'cart_state.dart';

class CartCubit extends Cubit<CartState> {
  CartCubit(this._cartRepo, this._sessionCubit) : super(const CartState()) {
    _trackedSessionId = _sessionCubit.state.session?.sessionId;
    _sessionSub = _sessionCubit.stream.listen(_onSessionStateChanged);
  }

  final CartRepository _cartRepo;
  final SessionCubit _sessionCubit;

  StreamSubscription<SessionState>? _sessionSub;
  String? _trackedSessionId;
  Timer? _bannerHideTimer;
  Future<void> _operationTail = Future<void>.value();
  int _queuedCount = 0;

  void _onSessionStateChanged(SessionState sessionState) {
    if (isClosed) return;
    final nextId = sessionState.session?.sessionId;
    if (nextId == null) {
      if (_trackedSessionId != null) {
        _trackedSessionId = null;
        _resetPerSessionState();
      }
      return;
    }
    if (_trackedSessionId != nextId) {
      final hadPrevious = _trackedSessionId != null;
      _trackedSessionId = nextId;
      if (hadPrevious) {
        _resetPerSessionState();
      }
    }
  }

  void _resetPerSessionState() {
    _bannerHideTimer?.cancel();
    if (!isClosed) {
      emit(const CartState());
    }
  }

  String get _sessionId => _sessionCubit.state.session?.sessionId ?? '';

  /// Serializes scan and cart mutation commands in strict FIFO order so rapid
  /// consecutive USB HID barcode scans or taps are never silently dropped.
  Future<T> _enqueue<T>(
    Future<T> Function() task, {
    required T fallbackOnClosed,
  }) {
    final completer = Completer<T>();
    _queuedCount++;
    _operationTail = _operationTail.then((_) async {
      _queuedCount = (_queuedCount - 1).clamp(0, 1 << 20);
      if (isClosed) {
        if (!completer.isCompleted) completer.complete(fallbackOnClosed);
        return;
      }
      try {
        final value = await task();
        if (!completer.isCompleted) completer.complete(value);
      } catch (e, st) {
        if (!completer.isCompleted) completer.completeError(e, st);
      }
    });
    return completer.future;
  }

  Future<bool> addItemByScan(
    String rawBarcode, {
    int? measuredWeightG,
    CartItemSourceX source = CartItemSourceX.scanner,
  }) async {
    final barcode = rawBarcode.trim();
    if (barcode.isEmpty) return false;
    if (_sessionId.isEmpty) return false;

    return _enqueue<bool>(
      () => _performAddItemByScan(
        barcode,
        measuredWeightG: measuredWeightG,
        source: source,
      ),
      fallbackOnClosed: false,
    );
  }

  Future<bool> _performAddItemByScan(
    String barcode, {
    int? measuredWeightG,
    CartItemSourceX source = CartItemSourceX.scanner,
  }) async {
    final sid = _sessionId;
    if (sid.isEmpty || isClosed) return false;

    _bannerHideTimer?.cancel();
    emit(state.copyWith(
      isAdding: true,
      bannerKind: WeightBannerKind.verifying,
      clearRemovedItem: true,
      pendingQueueLength: _queuedCount,
    ));

    final result = await _cartRepo.addItem(
      sessionId: sid,
      barcode: barcode,
      measuredWeightG: measuredWeightG,
      source: source,
    );

    if (isClosed) return false;

    return result.fold(
      (failure) {
        emit(state.copyWith(
          isAdding: false,
          bannerKind: WeightBannerKind.mismatch,
          bannerMessage: failure.message,
          clearRemovedItem: true,
          pendingQueueLength: _queuedCount,
        ));
        return false;
      },
      (addResult) {
        if (addResult.isWeightMismatch) {
          if (addResult.session != null) {
            _sessionCubit.setSession(addResult.session!);
          }
          emit(state.copyWith(
            isAdding: false,
            bannerKind: WeightBannerKind.mismatch,
            bannerMessage: addResult.message,
            lastExpectedG: addResult.expectedWeightG,
            lastMeasuredG: addResult.measuredWeightG ?? measuredWeightG,
            lastItemNameAr: addResult.itemNameAr,
            lastItemNameEn: addResult.itemNameEn,
            clearRemovedItem: true,
            pendingQueueLength: _queuedCount,
          ));
          return false;
        }
        if (!addResult.success) {
          emit(state.copyWith(
            isAdding: false,
            bannerKind: WeightBannerKind.mismatch,
            bannerMessage: addResult.message,
            clearRemovedItem: true,
            pendingQueueLength: _queuedCount,
          ));
          return false;
        }
        if (addResult.session != null) {
          _sessionCubit.setSession(addResult.session!);
        } else {
          _sessionCubit.refresh();
        }
        emit(state.copyWith(
          isAdding: false,
          bannerKind: WeightBannerKind.success,
          bannerMessage: addResult.message.isEmpty ? null : addResult.message,
          lastExpectedG: addResult.expectedWeightG,
          lastMeasuredG: addResult.measuredWeightG ?? measuredWeightG,
          lastItemNameAr: addResult.itemNameAr,
          lastItemNameEn: addResult.itemNameEn,
          clearRemovedItem: true,
          pendingQueueLength: _queuedCount,
        ));
        _scheduleAutoDismiss(WeightBannerKind.success);
        return true;
      },
    );
  }

  Future<bool> decrementItem(String itemId) async {
    final sid = _sessionId;
    if (sid.isEmpty || itemId.isEmpty) return false;

    return _enqueue<bool>(
      () => _performDecrementItem(itemId),
      fallbackOnClosed: false,
    );
  }

  Future<bool> _performDecrementItem(String itemId) async {
    final sid = _sessionId;
    final session = _sessionCubit.state.session;
    if (sid.isEmpty || session == null || isClosed) return false;

    final existing = session.items
        .where((i) => i.id == itemId || i.effectiveIds.contains(itemId))
        .firstOrNull;
    if (existing == null) return false;

    if (session.isOfflineMode && existing.quantity <= 1) {
      return _performRemoveItem(itemId);
    }

    final result = await _cartRepo.decrementItem(sessionId: sid, itemId: itemId);
    if (isClosed) return false;

    return result.fold(
      (f) {
        final latestCached = _cartRepo.localEngine.getSession(sid);
        if (latestCached != null &&
            SessionSummary.isNewerVersion(
                latestCached.version, session.version)) {
          _sessionCubit.setSession(latestCached);
        }
        emit(state.copyWith(
          isAdding: false,
          bannerKind: WeightBannerKind.mismatch,
          bannerMessage: f.message,
        ));
        return false;
      },
      (updatedSession) {
        _sessionCubit.setSession(updatedSession);
        if (!updatedSession.isOfflineMode) {
          emit(state.copyWith(
            isAdding: false,
            bannerKind: WeightBannerKind.removalRequested,
            lastRemovedItem: existing,
          ));
          _scheduleAutoDismiss(WeightBannerKind.removalRequested);
        }
        return true;
      },
    );
  }

  Future<bool> removeItem(String itemId) async {
    final sid = _sessionId;
    if (sid.isEmpty || itemId.isEmpty) return false;

    return _enqueue<bool>(
      () => _performRemoveItem(itemId),
      fallbackOnClosed: false,
    );
  }

  Future<bool> _performRemoveItem(String itemId) async {
    final sid = _sessionId;
    final session = _sessionCubit.state.session;
    if (sid.isEmpty || session == null || isClosed) return false;

    final removedItem = session.items
        .where((i) => i.id == itemId || i.effectiveIds.contains(itemId))
        .firstOrNull;

    _bannerHideTimer?.cancel();

    final result = await _cartRepo.removeItem(sessionId: sid, itemId: itemId);
    if (isClosed) return false;

    return result.fold(
      (f) {
        final latestCached = _cartRepo.localEngine.getSession(sid);
        if (latestCached != null &&
            SessionSummary.isNewerVersion(
                latestCached.version, session.version)) {
          _sessionCubit.setSession(latestCached);
        }
        emit(state.copyWith(
          isAdding: false,
          bannerKind: WeightBannerKind.mismatch,
          bannerMessage: f.message,
        ));
        return false;
      },
      (updatedSession) {
        _sessionCubit.setSession(updatedSession);
        final kind = updatedSession.isOfflineMode
            ? WeightBannerKind.removed
            : WeightBannerKind.removalRequested;
        emit(state.copyWith(
          isAdding: false,
          bannerKind: kind,
          lastRemovedItem: removedItem,
        ));
        _scheduleAutoDismiss(kind);
        return true;
      },
    );
  }

  /// Re-appends the most recently removed item (offline) or cancels pending
  /// removal requests on the server (online `CancelItemRemoval`).
  Future<bool> undoRemove() async {
    final sid = _sessionId;
    final item = state.lastRemovedItem;
    if (sid.isEmpty || item == null) return false;

    return _enqueue<bool>(
      () => _performUndoRemove(item),
      fallbackOnClosed: false,
    );
  }

  Future<bool> _performUndoRemove(SessionItem item) async {
    final sid = _sessionId;
    final session = _sessionCubit.state.session;
    if (sid.isEmpty || session == null || isClosed) return false;

    _bannerHideTimer?.cancel();

    if (!session.isOfflineMode) {
      final liveItem = session.items
          .where((i) => i.barcode == item.barcode || i.id == item.id)
          .firstOrNull;
      final pendingIds =
          liveItem?.effectivePendingRemovalIds ?? item.effectiveIds;
      final res = await _cartRepo.cancelItemRemoval(
        sessionId: sid,
        itemIds: pendingIds,
      );
      if (isClosed) return false;
      return res.fold(
        (f) {
          emit(state.copyWith(
            isAdding: false,
            bannerKind: WeightBannerKind.mismatch,
            bannerMessage: f.message,
          ));
          return false;
        },
        (updated) {
          _sessionCubit.setSession(updated);
          emit(state.copyWith(
            isAdding: false,
            bannerKind: WeightBannerKind.restored,
            clearRemovedItem: true,
          ));
          _scheduleAutoDismiss(WeightBannerKind.restored);
          return true;
        },
      );
    }

    final result = await _cartRepo.restoreItem(sessionId: sid, item: item);
    if (isClosed) return false;

    return result.fold(
      (f) {
        final latestCached = _cartRepo.localEngine.getSession(sid);
        if (latestCached != null &&
            SessionSummary.isNewerVersion(
                latestCached.version, session.version)) {
          _sessionCubit.setSession(latestCached);
        }
        emit(state.copyWith(
          isAdding: false,
          bannerKind: WeightBannerKind.mismatch,
          bannerMessage: f.message,
        ));
        return false;
      },
      (updatedSession) {
        _sessionCubit.setSession(updatedSession);
        emit(state.copyWith(
          isAdding: false,
          bannerKind: WeightBannerKind.restored,
          clearRemovedItem: true,
        ));
        _scheduleAutoDismiss(WeightBannerKind.restored);
        return true;
      },
    );
  }

  Future<bool> cancelItemRemoval(SessionItem item) async {
    final sid = _sessionId;
    if (sid.isEmpty || item.effectivePendingRemovalIds.isEmpty) return false;

    return _enqueue<bool>(
      () async {
        final res = await _cartRepo.cancelItemRemoval(
          sessionId: sid,
          itemIds: item.effectivePendingRemovalIds,
        );
        if (isClosed) return false;
        return res.fold(
          (f) {
            final current = _sessionCubit.state.session;
            final latestCached = _cartRepo.localEngine.getSession(sid);
            if (current != null &&
                latestCached != null &&
                SessionSummary.isNewerVersion(
                    latestCached.version, current.version)) {
              _sessionCubit.setSession(latestCached);
            }
            emit(state.copyWith(
              isAdding: false,
              bannerKind: WeightBannerKind.mismatch,
              bannerMessage: f.message,
            ));
            return false;
          },
          (updated) {
            _sessionCubit.setSession(updated);
            emit(state.copyWith(
              isAdding: false,
              bannerKind: WeightBannerKind.restored,
              clearRemovedItem: true,
            ));
            _scheduleAutoDismiss(WeightBannerKind.restored);
            return true;
          },
        );
      },
      fallbackOnClosed: false,
    );
  }

  Future<bool> confirmExitChoice({
    required String pendingMovementId,
    required String expectedVersion,
    required List<String> sessionItemIds,
    bool needsStaff = false,
  }) async {
    final sid = _sessionId;
    if (sid.isEmpty) return false;

    return _enqueue<bool>(
      () async {
        emit(state.copyWith(isAdding: true));
        final res = await _cartRepo.confirmExitChoice(
          sessionId: sid,
          pendingMovementId: pendingMovementId,
          expectedVersion: expectedVersion,
          sessionItemIds: sessionItemIds,
          needsStaff: needsStaff,
        );
        if (isClosed) return false;
        return res.fold(
          (f) {
            final current = _sessionCubit.state.session;
            final latestCached = _cartRepo.localEngine.getSession(sid);
            if (current != null &&
                latestCached != null &&
                SessionSummary.isNewerVersion(
                    latestCached.version, current.version)) {
              _sessionCubit.setSession(latestCached);
            }
            emit(state.copyWith(
              isAdding: false,
              bannerKind: WeightBannerKind.mismatch,
              bannerMessage: f.message,
            ));
            return false;
          },
          (updated) {
            _sessionCubit.setSession(updated);
            emit(state.copyWith(isAdding: false, clearBanner: true));
            return true;
          },
        );
      },
      fallbackOnClosed: false,
    );
  }

  Future<bool> requestStaff({String? reason}) async {
    final sid = _sessionId;
    if (sid.isEmpty) return false;

    return _enqueue<bool>(
      () async {
        final res = await _cartRepo.requestStaff(sessionId: sid, reason: reason);
        if (isClosed) return false;
        return res.fold(
          (f) {
            emit(state.copyWith(
              bannerKind: WeightBannerKind.mismatch,
              bannerMessage: f.message,
            ));
            return false;
          },
          (updated) {
            _sessionCubit.setSession(updated);
            emit(state.copyWith(
              bannerKind: WeightBannerKind.staffNotified,
            ));
            _scheduleAutoDismiss(WeightBannerKind.staffNotified);
            return true;
          },
        );
      },
      fallbackOnClosed: false,
    );
  }

  // -------------------------------------------------------------------------
  // Payment Commands
  // -------------------------------------------------------------------------

  Future<void> loadPaymentMethods() async {
    final sid = _sessionId;
    if (sid.isEmpty) return;
    emit(state.copyWith(
      isLoadingPaymentMethods: true,
      clearPaymentError: true,
    ));
    final res = await _cartRepo.getPaymentMethods(sid);
    if (isClosed) return;
    res.fold(
      (f) => emit(state.copyWith(
        isLoadingPaymentMethods: false,
        paymentError: f.message,
        paymentMethods: CartRepository.offlineFallbackMethods.methods,
      )),
      (avail) => emit(state.copyWith(
        isLoadingPaymentMethods: false,
        paymentMethods: avail.methods,
        clearPaymentError: true,
      )),
    );
  }

  Future<PaymentTransaction?> initiatePayment(String paymentMethodCode) async {
    final sid = _sessionId;
    if (sid.isEmpty) return null;

    return _enqueue<PaymentTransaction?>(
      () async {
        emit(state.copyWith(isAdding: true, clearPaymentError: true));
        final res = await _cartRepo.initiatePayment(
          sessionId: sid,
          paymentMethodCode: paymentMethodCode,
        );
        if (isClosed) return null;
        return res.fold(
          (f) {
            emit(state.copyWith(
              isAdding: false,
              bannerKind: WeightBannerKind.mismatch,
              bannerMessage: f.message,
              paymentError: f.message,
            ));
            return null;
          },
          (initRes) {
            _sessionCubit.setSession(initRes.session);
            if (initRes.payment.status == PaymentStatusX.succeeded) {
              _sessionCubit.setCheckout(CheckoutResult(
                sessionId: sid,
                cartId: initRes.session.cartId,
                totalPaidMinor: initRes.payment.amountMinor,
                receiptHash: initRes.payment.receiptNumber ??
                    initRes.payment.referenceCode ??
                    initRes.payment.id,
                closedAt:
                    initRes.payment.completedAtUtc ?? DateTime.now().toUtc(),
                itemsCount: initRes.session.itemsCount,
                paymentMethod: initRes.payment.paymentMethodCode,
              ));
            }
            emit(state.copyWith(
              isAdding: false,
              activePaymentTx: initRes.payment,
              clearBanner: true,
              clearPaymentError: true,
            ));
            return initRes.payment;
          },
        );
      },
      fallbackOnClosed: null,
    );
  }

  Future<bool> submitTransferProof({
    required String paymentId,
    String? senderIdentifier,
    String? senderReference,
  }) async {
    final sid = _sessionId;
    if (sid.isEmpty) return false;
    emit(state.copyWith(isAdding: true, clearPaymentError: true));
    final res = await _cartRepo.submitTransferProof(
      sessionId: sid,
      paymentId: paymentId,
      senderIdentifier: senderIdentifier,
      senderReference: senderReference,
    );
    if (isClosed) return false;
    return res.fold(
      (f) {
        emit(state.copyWith(isAdding: false, paymentError: f.message));
        return false;
      },
      (tx) {
        emit(state.copyWith(
          isAdding: false,
          activePaymentTx: tx,
          clearPaymentError: true,
        ));
        return true;
      },
    );
  }

  Future<bool> cancelActivePayment(String paymentId) async {
    final sid = _sessionId;
    if (sid.isEmpty) return false;
    emit(state.copyWith(isAdding: true, clearPaymentError: true));
    final res = await _cartRepo.cancelPayment(
      sessionId: sid,
      paymentId: paymentId,
    );
    if (isClosed) return false;
    return res.fold(
      (f) {
        emit(state.copyWith(isAdding: false, paymentError: f.message));
        return false;
      },
      (_) {
        final cur = _sessionCubit.state.session;
        if (cur != null) {
          _sessionCubit.setSession(cur.copyWith(clearActivePayment: true));
        }
        emit(state.copyWith(
          isAdding: false,
          clearActivePaymentTx: true,
          clearPaymentError: true,
        ));
        return true;
      },
    );
  }

  Future<bool> simulateMockPayment({
    required String paymentId,
    required bool succeed,
  }) async {
    emit(state.copyWith(isAdding: true, clearPaymentError: true));
    final res = await _cartRepo.simulateMockPayment(
      paymentId: paymentId,
      succeed: succeed,
    );
    if (isClosed) return false;
    return res.fold(
      (f) {
        emit(state.copyWith(isAdding: false, paymentError: f.message));
        return false;
      },
      (tx) {
        emit(state.copyWith(isAdding: false, activePaymentTx: tx));
        return true;
      },
    );
  }

  Future<bool> checkout({String paymentMethod = 'card'}) async {
    final sid = _sessionId;
    if (sid.isEmpty) return false;

    return _enqueue<bool>(
      () => _performCheckout(paymentMethod: paymentMethod),
      fallbackOnClosed: false,
    );
  }

  Future<bool> _performCheckout({String paymentMethod = 'card'}) async {
    final sid = _sessionId;
    if (sid.isEmpty || isClosed) return false;
    final currentItemsCount = _sessionCubit.state.session?.itemsCount ?? 0;
    _bannerHideTimer?.cancel();
    emit(state.copyWith(isAdding: true, clearBanner: true));
    final result = await _cartRepo.checkout(
      sid,
      paymentMethod: paymentMethod,
      itemsCount: currentItemsCount,
    );
    if (isClosed) return false;

    return result.fold(
      (f) {
        emit(state.copyWith(
          isAdding: false,
          bannerKind: WeightBannerKind.mismatch,
          bannerMessage: f.message,
        ));
        return false;
      },
      (checkoutResult) {
        _sessionCubit.setCheckout(checkoutResult);
        emit(state.copyWith(isAdding: false, clearBanner: true));
        return true;
      },
    );
  }

  void _scheduleAutoDismiss(WeightBannerKind expectedKind) {
    _bannerHideTimer?.cancel();
    _bannerHideTimer = Timer(const Duration(milliseconds: 3500), () {
      if (!isClosed && state.bannerKind == expectedKind) {
        emit(state.copyWith(clearBanner: true));
      }
    });
  }

  void dismissBanner() {
    if (isClosed) return;
    _bannerHideTimer?.cancel();
    emit(state.copyWith(clearBanner: true));
  }

  @override
  Future<void> close() async {
    _bannerHideTimer?.cancel();
    await _sessionSub?.cancel();
    return super.close();
  }
}
