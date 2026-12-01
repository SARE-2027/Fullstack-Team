import 'dart:io';
import 'dart:math';

import '../../../../core/api/api_client.dart';
import '../../../../core/api/api_error.dart';
import '../../../../core/api/cart_hub_client.dart';
import '../../../../core/config/kiosk_config.dart';
import '../../../../core/error/either.dart';
import '../../../../core/error/exceptions.dart';
import '../../../../core/error/failures.dart';
import '../../../../core/storage/session_store.dart';
import '../../../session/data/models/session_models.dart';
import 'local_smart_cart_engine.dart';

class CartRepository {
  CartRepository(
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

  String? _deviceBootId;
  int _lastSequence = 0;
  String? _sequenceSessionId;

  LocalSmartCartEngine get localEngine => _localEngine;
  bool get isScaleReady => _config?.isScaleReady ?? true;

  Future<({String bootId, int sequence})> _nextMovementMeta(
    SessionSummary session,
  ) async {
    if (session.sessionId != _sequenceSessionId) {
      _lastSequence = 0;
      _sequenceSessionId = session.sessionId;
      final saved = await _store?.loadDeviceSequence();
      if (saved != null) {
        _deviceBootId ??= saved.deviceBootId;
        if (saved.sessionId == session.sessionId) {
          _lastSequence = max(_lastSequence, saved.lastSequence);
        }
      }
    } else if (_deviceBootId == null) {
      final saved = await _store?.loadDeviceSequence();
      if (saved != null) {
        _deviceBootId = saved.deviceBootId;
        if (saved.sessionId == session.sessionId) {
          _lastSequence = max(_lastSequence, saved.lastSequence);
        }
      }
    }
    _deviceBootId ??= _newGuid();
    final nextSeq = max(_lastSequence, session.lastMovementSequence) + 1;
    return (bootId: _deviceBootId!, sequence: nextSeq);
  }

  Future<void> _recordSequence(String sessionId, int seq) async {
    if (_sequenceSessionId != sessionId) {
      _sequenceSessionId = sessionId;
      _lastSequence = seq;
    } else {
      _lastSequence = max(_lastSequence, seq);
    }
    if (_deviceBootId != null) {
      await _store?.saveDeviceSequence(
        deviceBootId: _deviceBootId!,
        lastSequence: _lastSequence,
        sessionId: sessionId,
      );
    }
  }

  Future<Result<AddItemResult>> addItem({
    required String sessionId,
    required String barcode,
    int? measuredWeightG,
    CartItemSourceX source = CartItemSourceX.scanner,
    String? eventId,
  }) async {
    final normalizedBarcode = barcode.trim();
    final catalogProduct = LocalSmartCartEngine.findByBarcode(normalizedBarcode);
    final cachedSession = _localEngine.getSession(sessionId);

    // Offline session -> local decision engine
    if (cachedSession != null && cachedSession.isOfflineMode) {
      final effectiveWeightG =
          isScaleReady ? (measuredWeightG ?? catalogProduct?.weightG) : null;
      final localResult = _localEngine.processItemDetection(
        sessionId: sessionId,
        barcode: normalizedBarcode,
        measuredWeightG: effectiveWeightG,
        source: source == CartItemSourceX.manual
            ? CartItemSourceX.scanner
            : source,
        isScaleReady: isScaleReady,
      );
      if (!localResult.success && !localResult.isWeightMismatch) {
        return Left(ServerFailure(localResult.message));
      }
      if (localResult.session != null) {
        await _store?.saveSnapshot(localResult.session!.toJson());
      }
      return Right(localResult);
    }

    // Online session via SignalR CartHub (`ReportCartMovement`)
    if (_hub != null && cachedSession != null && !cachedSession.isOfflineMode) {
      try {
        await _hub.ensureConnectedAndJoined(
          cartId: cachedSession.cartId,
          configuredHardwareToken: _config?.hardwareToken,
        );
      } on HubInvocationException catch (e) {
        return Left(ServerFailure(e.formatted));
      } on SocketException catch (e) {
        return Left(NetworkFailure(e.message));
      } on NetworkException catch (e) {
        return Left(NetworkFailure(e.message));
      } on Exception catch (e) {
        return Left(ServerFailure(e.toString()));
      }

      VariantLookup? variant;
      if (isScaleReady && measuredWeightG == null) {
        try {
          variant = await _api.getVariantByBarcode(normalizedBarcode);
        } on ApiException catch (e) {
          if (e.statusCode == 404) {
            return Left(ServerFailure(
              'UNKNOWN_BARCODE: No active product matching barcode "$normalizedBarcode".',
            ));
          }
        } on Exception catch (_) {}
      }

      final meta = await _nextMovementMeta(cachedSession);
      final evId = eventId ?? _newGuid();
      final movId = _newGuid();
      final now = DateTime.now().toUtc();

      // Guard: Device must NEVER send Manual (2); Scan requires Scanner (1).
      final enterSource = source == CartItemSourceX.vision
          ? CartItemSourceX.vision
          : CartItemSourceX.scanner;

      final List<CartMovementItemRequest> items;
      final BasketWeightDto? weight;
      final int? deltaWeightG;

      if (!isScaleReady) {
        // !isScaleReady -> Scan-only with Weight == null
        deltaWeightG = null;
        weight = null;
        items = [
          CartMovementItemRequest(
            action: CartItemActionX.scan,
            barcode: normalizedBarcode,
            source: CartItemSourceX.scanner,
          ),
        ];
      } else {
        final effectiveUnitG =
            measuredWeightG ?? variant?.weightG ?? catalogProduct?.weightG ?? 0;
        deltaWeightG = effectiveUnitG;
        final beforeG = cachedSession.basketWeightG ??
            cachedSession.computedExpectedBasketWeightG ??
            cachedSession.totalExpectedWeightG;
        final afterG = max(0, beforeG + effectiveUnitG);
        weight = BasketWeightDto(
          beforeG: beforeG,
          afterG: afterG,
          isStable: true,
        );
        items = [
          CartMovementItemRequest(
            action: CartItemActionX.scan,
            barcode: normalizedBarcode,
            source: CartItemSourceX.scanner,
          ),
          CartMovementItemRequest(
            action: CartItemActionX.enter,
            barcode: normalizedBarcode,
            source: enterSource,
          ),
        ];
      }

      final req = CartMovementRequest(
        eventId: evId,
        movementId: movId,
        sequence: meta.sequence,
        deviceBootId: meta.bootId,
        startedAtUtc: now,
        endedAtUtc: now,
        items: items,
        weight: weight,
      );

      return _sendMovementWithRetry(
        sessionId: sessionId,
        cartId: cachedSession.cartId,
        request: req,
        catalogProduct: catalogProduct,
        variant: variant,
        measuredDeltaG: deltaWeightG,
      );
    }

    // Fallback when hub is unavailable (e.g., isolated unit test without hub).
    if (cachedSession != null) {
      final effectiveWeightG =
          isScaleReady ? (measuredWeightG ?? catalogProduct?.weightG) : null;
      final localResult = _localEngine.processItemDetection(
        sessionId: sessionId,
        barcode: normalizedBarcode,
        measuredWeightG: effectiveWeightG,
        source: source == CartItemSourceX.manual
            ? CartItemSourceX.scanner
            : source,
        isScaleReady: isScaleReady,
      );
      if (!localResult.success && !localResult.isWeightMismatch) {
        return Left(ServerFailure(localResult.message));
      }
      return Right(localResult);
    }
    return const Left(ServerFailure('Active session not found.'));
  }

  Future<Result<AddItemResult>> _sendMovementWithRetry({
    required String sessionId,
    required String cartId,
    required CartMovementRequest request,
    KioskCatalogProduct? catalogProduct,
    VariantLookup? variant,
    int? measuredDeltaG,
  }) async {
    CartMovementResult? result;
    for (var attempt = 0; attempt < 2; attempt++) {
      try {
        if (attempt > 0 && !_hub!.isJoined) {
          await _hub.ensureConnectedAndJoined(
            cartId: cartId,
            configuredHardwareToken: _config?.hardwareToken,
          );
        }
        result = await _hub!.reportCartMovement(sessionId, request);
        break;
      } on HubInvocationException catch (e) {
        return Left(ServerFailure(e.formatted));
      } on NetworkException catch (e) {
        if (attempt == 1) return Left(NetworkFailure(e.message));
      } on SocketException catch (e) {
        if (attempt == 1) return Left(NetworkFailure(e.message));
      } on Exception catch (e) {
        return Left(UnknownFailure(e.toString()));
      }
    }

    if (result == null) {
      return const Left(NetworkFailure('Movement acknowledgement lost.'));
    }

    await _recordSequence(sessionId, max(request.sequence, result.nextSequence - 1));
    _localEngine.cacheSession(result.session);
    await _store?.saveSnapshot(result.session.toJson());

    final reason = result.movement.reasonCode;
    final rejectedItem = result.movement.items
        .where((i) =>
            i.outcome.toLowerCase() == 'rejected' ||
            i.reasonCode == 'UNKNOWN_BARCODE' ||
            i.reasonCode == 'PRODUCT_UNAVAILABLE')
        .firstOrNull;

    if (rejectedItem != null &&
        result.movement.status.toLowerCase() != 'accepted') {
      final code = rejectedItem.reasonCode ?? reason ?? 'VALIDATION_FAILED';
      return Left(ServerFailure('$code: ${rejectedItem.outcome}'));
    }

    final isMismatch = reason == 'MOVEMENT_WEIGHT_MISMATCH' ||
        reason == 'BASKET_WEIGHT_MISMATCH' ||
        reason == 'WEIGHT_CONTINUITY_MISMATCH' ||
        result.session.basketState == BasketStateX.needsStaff;

    if (isMismatch) {
      return Right(AddItemResult(
        success: false,
        message:
            '${reason ?? 'BASKET_WEIGHT_MISMATCH'}: ${result.session.staffRequestReason ?? 'Weight discrepancy detected.'}',
        isWeightMismatch: true,
        expectedWeightG: variant?.weightG ?? catalogProduct?.weightG,
        measuredWeightG: measuredDeltaG,
        session: result.session,
        itemNameAr: variant?.productNameAr ?? catalogProduct?.nameAr,
        itemNameEn: variant?.productNameEn ?? catalogProduct?.nameEn,
        errorCode: reason ?? 'BASKET_WEIGHT_MISMATCH',
      ));
    }

    final matchedItem = result.movement.items.firstOrNull;
    return Right(AddItemResult(
      success: true,
      message: 'Item added',
      expectedWeightG:
          matchedItem?.expectedWeightG ?? variant?.weightG ?? catalogProduct?.weightG,
      measuredWeightG: measuredDeltaG,
      session: result.session,
      itemNameAr: variant?.productNameAr ?? catalogProduct?.nameAr,
      itemNameEn: variant?.productNameEn ?? catalogProduct?.nameEn,
    ));
  }

  /// Decrements a coalesced item by 1 unit.
  /// - Offline: decrements immediately in [LocalSmartCartEngine].
  /// - Online: invokes `RemoveSessionItem` on one non-pending unit ID in `mergedIds`.
  Future<Result<SessionSummary>> decrementItem({
    required String sessionId,
    required String itemId,
  }) async {
    final cached = _localEngine.getSession(sessionId);
    if (cached != null && !cached.isOfflineMode && _hub != null) {
      final item = cached.items
          .where((i) => i.id == itemId || i.effectiveIds.contains(itemId))
          .firstOrNull;
      if (item == null) {
        return const Left(ServerFailure('Could not remove item from session.'));
      }
      final nonPending = item.nonPendingIds;
      if (nonPending.isEmpty) {
        return Right(cached);
      }
      try {
        final summary =
            await _hub.removeSessionItem(sessionId, nonPending.first);
        _localEngine.cacheSession(summary);
        await _store?.saveSnapshot(summary.toJson());
        return Right(summary);
      } on HubInvocationException catch (e) {
        return Left(ServerFailure(e.formatted));
      } on Exception catch (e) {
        if (e is NetworkException) return Left(NetworkFailure(e.message));
        return Left(UnknownFailure(e.toString()));
      }
    }

    final updatedLocal =
        _localEngine.decrementItem(sessionId: sessionId, itemId: itemId);
    if (updatedLocal != null) {
      await _store?.saveSnapshot(updatedLocal.toJson());
      return Right(updatedLocal);
    }
    return const Left(ServerFailure('Could not remove item from session.'));
  }

  /// Removes a coalesced item card.
  /// - Offline: removes immediately in [LocalSmartCartEngine].
  /// - Online: invokes `RemoveSessionItem` on all non-pending IDs in `mergedIds`.
  Future<Result<SessionSummary>> removeItem({
    required String sessionId,
    required String itemId,
  }) async {
    final cached = _localEngine.getSession(sessionId);
    if (cached != null && !cached.isOfflineMode && _hub != null) {
      final item = cached.items
          .where((i) => i.id == itemId || i.effectiveIds.contains(itemId))
          .firstOrNull;
      if (item == null) {
        return const Left(ServerFailure('Could not remove item from session.'));
      }
      final nonPending = item.nonPendingIds;
      if (nonPending.isEmpty) {
        return Right(cached);
      }
      SessionSummary? latest;
      try {
        for (final unitId in nonPending) {
          latest = await _hub.removeSessionItem(sessionId, unitId);
        }
        if (latest == null) {
          return Right(cached);
        }
        return Right(latest);
      } on HubInvocationException catch (e) {
        return Left(ServerFailure(e.formatted));
      } on Exception catch (e) {
        if (e is NetworkException) return Left(NetworkFailure(e.message));
        if (e is SocketException) return Left(NetworkFailure(e.message));
        return Left(UnknownFailure(e.toString()));
      } finally {
        if (latest != null) {
          _localEngine.cacheSession(latest);
          await _store?.saveSnapshot(latest.toJson());
        }
      }
    }

    final updatedLocal =
        _localEngine.removeItem(sessionId: sessionId, itemId: itemId);
    if (updatedLocal != null) {
      await _store?.saveSnapshot(updatedLocal.toJson());
      return Right(updatedLocal);
    }
    return const Left(ServerFailure('Could not remove item from session.'));
  }

  /// Cancels pending removal intent on online unit IDs (`CancelItemRemoval`).
  Future<Result<SessionSummary>> cancelItemRemoval({
    required String sessionId,
    required List<String> itemIds,
  }) async {
    final cached = _localEngine.getSession(sessionId);
    if (cached == null || cached.isOfflineMode || _hub == null) {
      return cached != null
          ? Right(cached)
          : const Left(ServerFailure('Active session not found.'));
    }
    if (itemIds.isEmpty) {
      return Right(cached);
    }
    SessionSummary? latest;
    try {
      for (final unitId in itemIds) {
        latest = await _hub.cancelItemRemoval(sessionId, unitId);
      }
      if (latest == null) {
        return Right(cached);
      }
      return Right(latest);
    } on HubInvocationException catch (e) {
      return Left(ServerFailure(e.formatted));
    } on Exception catch (e) {
      if (e is NetworkException) return Left(NetworkFailure(e.message));
      if (e is SocketException) return Left(NetworkFailure(e.message));
      return Left(UnknownFailure(e.toString()));
    } finally {
      if (latest != null) {
        _localEngine.cacheSession(latest);
        await _store?.saveSnapshot(latest.toJson());
      }
    }
  }

  /// Re-appends a previously removed offline item to the current session (Undo).
  Future<Result<SessionSummary>> restoreItem({
    required String sessionId,
    required SessionItem item,
  }) async {
    final current = _localEngine.getSession(sessionId);
    if (current == null || !current.isOpen) {
      return const Left(ServerFailure('Active session not found.'));
    }

    final updatedItems = SessionSummary.coalesceItems([...current.items, item]);
    final updatedTotal =
        updatedItems.fold<int>(0, (sum, i) => sum + i.lineTotalMinor);
    final updatedCount =
        updatedItems.fold<int>(0, (sum, i) => sum + i.quantity);
    final updatedWeight = updatedItems
        .where((i) => i.basketPresence == BasketPresenceX.inside)
        .fold<int>(0, (sum, i) => sum + i.lineExpectedWeightG);
    final updated = current.copyWith(
      items: updatedItems,
      itemsCount: updatedCount,
      totalMinor: updatedTotal,
      basketWeightG: (current.basketWeightG ?? 0) + item.lineExpectedWeightG,
      expectedBasketWeightG: updatedWeight,
      updatedAt: DateTime.now().toUtc(),
    );
    _localEngine.cacheSession(updated);
    await _store?.saveSnapshot(updated.toJson());
    return Right(updated);
  }

  /// Confirms customer choice for an ambiguous pending exit (`ConfirmExitChoice`).
  Future<Result<SessionSummary>> confirmExitChoice({
    required String sessionId,
    required String pendingMovementId,
    required String expectedVersion,
    required List<String> sessionItemIds,
    bool needsStaff = false,
  }) async {
    final cached = _localEngine.getSession(sessionId);
    if (cached == null || _hub == null || cached.isOfflineMode) {
      return const Left(ServerFailure('Exit confirmation requires online connection.'));
    }
    final meta = await _nextMovementMeta(cached);
    final req = ConfirmExitChoicePayload(
      eventId: _newGuid(),
      movementId: _newGuid(),
      sequence: meta.sequence,
      deviceBootId: meta.bootId,
      pendingMovementId: pendingMovementId,
      expectedVersion: expectedVersion,
      sessionItemIds: sessionItemIds,
      needsStaff: needsStaff,
    );
    try {
      final result = await _hub.confirmExitChoice(sessionId, req);
      await _recordSequence(sessionId, max(meta.sequence, result.nextSequence - 1));
      _localEngine.cacheSession(result.session);
      await _store?.saveSnapshot(result.session.toJson());
      return Right(result.session);
    } on HubInvocationException catch (e) {
      return Left(ServerFailure(e.formatted));
    } on Exception catch (e) {
      if (e is NetworkException) return Left(NetworkFailure(e.message));
      return Left(UnknownFailure(e.toString()));
    }
  }

  /// Requests store staff assistance (`RequestStaff` on CartHub).
  Future<Result<SessionSummary>> requestStaff({
    required String sessionId,
    String? reason,
  }) async {
    final cached = _localEngine.getSession(sessionId);
    if (cached == null || cached.isOfflineMode || _hub == null || !_hub.isJoined) {
      return const Left(ServerFailure('Staff request requires active online session.'));
    }
    final meta = await _nextMovementMeta(cached);
    final payload = CartAuditCommandPayload(
      eventId: _newGuid(),
      movementId: _newGuid(),
      sequence: meta.sequence,
      deviceBootId: meta.bootId,
      expectedVersion: cached.version,
      reason: reason ?? 'CUSTOMER_REQUESTED_HELP',
    );
    try {
      final result = await _hub.requestStaff(sessionId, payload);
      await _recordSequence(sessionId, max(meta.sequence, result.nextSequence - 1));
      _localEngine.cacheSession(result.session);
      await _store?.saveSnapshot(result.session.toJson());
      return Right(result.session);
    } on HubInvocationException catch (e) {
      return Left(ServerFailure(e.formatted));
    } on Exception catch (e) {
      if (e is NetworkException) return Left(NetworkFailure(e.message));
      return Left(UnknownFailure(e.toString()));
    }
  }

  // -------------------------------------------------------------------------
  // Payment Flows (Section 5.2 & 5.3)
  // -------------------------------------------------------------------------

  static const AvailablePaymentMethods offlineFallbackMethods =
      AvailablePaymentMethods(
    currency: 'EGP',
    methods: [
      PaymentMethodInfo(
        code: 'card',
        providerKey: 'pos',
        nameAr: 'الدفع بالبطاقة البنكية (POS لا تلامسي)',
        nameEn: 'Pay with Bank Card (Contactless POS)',
        iconKey: 'card',
        sortOrder: 1,
      ),
      PaymentMethodInfo(
        code: 'wallet',
        providerKey: 'wallet',
        nameAr: 'الدفع بمحفظة الهاتف (إنستا باي / QR)',
        nameEn: 'Pay with Mobile Wallet (InstaPay / QR)',
        iconKey: 'wallet',
        sortOrder: 2,
      ),
      PaymentMethodInfo(
        code: 'cashier',
        providerKey: 'cash',
        nameAr: 'الدفع النقدي لدى الكاشير السريع',
        nameEn: 'Pay at Express Cashier Counter',
        iconKey: 'cash',
        sortOrder: 3,
      ),
    ],
  );

  Future<Result<AvailablePaymentMethods>> getPaymentMethods(
    String sessionId,
  ) async {
    final cached = _localEngine.getSession(sessionId);
    if (cached != null && cached.isOfflineMode) {
      return const Right(offlineFallbackMethods);
    }
    if (_hub != null && _hub.isJoined) {
      try {
        final methods = await _hub.getPaymentMethods(sessionId);
        return Right(methods);
      } on HubInvocationException catch (e) {
        return Left(ServerFailure(e.formatted));
      } on Exception catch (_) {}
    }
    try {
      final publicMethods = await _api.getPaymentMethods(channel: 'kiosk');
      if (publicMethods != null) return Right(publicMethods);
    } on Exception catch (_) {}

    if (cached == null) {
      return const Left(NetworkFailure('Failed to load payment methods.'));
    }
    return const Right(offlineFallbackMethods);
  }

  Future<Result<PaymentInitiationResponse>> initiatePayment({
    required String sessionId,
    required String paymentMethodCode,
    String? idempotencyKey,
  }) async {
    final cached = _localEngine.getSession(sessionId);
    if (cached != null && cached.isOfflineMode) {
      final res = _localEngine.checkout(
        sessionId,
        paymentMethod: paymentMethodCode,
      );
      if (res == null) {
        return const Left(ServerFailure('Active session not found.'));
      }
      final updated = _localEngine.getSession(sessionId) ?? cached;
      final tx = PaymentTransaction(
        id: _newGuid(),
        purpose: PaymentPurposeX.sessionCheckout,
        sessionId: sessionId,
        paymentMethodCode: paymentMethodCode,
        providerKey: paymentMethodCode,
        amountMinor: res.totalPaidMinor,
        status: PaymentStatusX.succeeded,
        idempotencyKey: idempotencyKey ?? _newGuid(),
        receiptNumber: res.receiptHash,
        createdAtUtc: res.closedAt,
        completedAtUtc: res.closedAt,
      );
      await _store?.clearSession();
      return Right(PaymentInitiationResponse(payment: tx, session: updated));
    }

    if (_hub != null && _hub.isJoined) {
      try {
        final res = await _hub.initiatePayment(
          sessionId,
          paymentMethodCode: paymentMethodCode,
          idempotencyKey: idempotencyKey ?? _newGuid(),
        );
        _localEngine.cacheSession(res.session);
        await _store?.saveSnapshot(res.session.toJson());
        return Right(res);
      } on HubInvocationException catch (e) {
        return Left(ServerFailure(e.formatted));
      } on Exception catch (e) {
        if (e is NetworkException) return Left(NetworkFailure(e.message));
        return Left(UnknownFailure(e.toString()));
      }
    }

    return const Left(NetworkFailure('SignalR hub is not connected.'));
  }

  Future<Result<PaymentTransaction>> submitTransferProof({
    required String sessionId,
    required String paymentId,
    String? senderIdentifier,
    String? senderReference,
  }) async {
    if (_hub == null || !_hub.isJoined) {
      return const Left(NetworkFailure('SignalR hub is not connected.'));
    }
    try {
      final tx = await _hub.submitTransferProof(
        sessionId,
        paymentId,
        senderIdentifier: senderIdentifier,
        senderReference: senderReference,
      );
      return Right(tx);
    } on HubInvocationException catch (e) {
      return Left(ServerFailure(e.formatted));
    } on Exception catch (e) {
      if (e is NetworkException) return Left(NetworkFailure(e.message));
      return Left(UnknownFailure(e.toString()));
    }
  }

  Future<Result<PaymentTransaction>> cancelPayment({
    required String sessionId,
    required String paymentId,
  }) async {
    if (_hub == null || !_hub.isJoined) {
      return const Left(NetworkFailure('SignalR hub is not connected.'));
    }
    try {
      final tx = await _hub.cancelPayment(sessionId, paymentId);
      return Right(tx);
    } on HubInvocationException catch (e) {
      return Left(ServerFailure(e.formatted));
    } on Exception catch (e) {
      if (e is NetworkException) return Left(NetworkFailure(e.message));
      return Left(UnknownFailure(e.toString()));
    }
  }

  Future<Result<PaymentTransaction>> simulateMockPayment({
    required String paymentId,
    required bool succeed,
  }) async {
    try {
      final tx = await _api.simulateMockPayment(
        paymentId: paymentId,
        succeed: succeed,
      );
      if (tx == null) {
        return const Left(ServerFailure('Empty mock payment response.'));
      }
      return Right(tx);
    } on ApiException catch (e) {
      final code = e.error.code;
      return Left(ServerFailure(
        code != null ? '$code: ${e.error.displayMessage}' : e.error.displayMessage,
      ));
    } on Exception catch (e) {
      if (e is NetworkException) return Left(NetworkFailure(e.message));
      return Left(UnknownFailure(e.toString()));
    }
  }

  Future<Result<CheckoutResult>> checkout(
    String sessionId, {
    String paymentMethod = 'card',
    int itemsCount = 0,
  }) async {
    final cached = _localEngine.getSession(sessionId);
    if (cached != null && cached.isOfflineMode) {
      final res = _localEngine.checkout(sessionId, paymentMethod: paymentMethod);
      if (res != null) {
        await _store?.clearSession();
        return Right(res);
      }
    }

    if (_hub != null && _hub.isJoined) {
      final initRes = await initiatePayment(
        sessionId: sessionId,
        paymentMethodCode: paymentMethod,
      );
      return initRes.fold(
        Left.new,
        (data) {
          final pay = data.payment;
          return Right(CheckoutResult(
            sessionId: sessionId,
            cartId: data.session.cartId,
            totalPaidMinor: pay.amountMinor,
            receiptHash: pay.receiptNumber ?? pay.referenceCode ?? pay.id,
            closedAt: pay.completedAtUtc ?? DateTime.now().toUtc(),
            itemsCount: data.session.itemsCount,
            paymentMethod: pay.paymentMethodCode,
          ));
        },
      );
    }

    final fallback = _localEngine.checkout(sessionId, paymentMethod: paymentMethod);
    if (fallback != null) return Right(fallback);
    return const Left(NetworkFailure('SignalR hub is not connected.'));
  }

  String _newGuid() {
    final r = Random.secure();
    String h(int n) => n.toRadixString(16).padLeft(2, '0');
    final bytes = List<int>.generate(16, (_) => r.nextInt(256));
    bytes[6] = (bytes[6] & 0x0F) | 0x40;
    bytes[8] = (bytes[8] & 0x3F) | 0x80;
    return '${bytes.sublist(0, 4).map(h).join()}'
        '-${bytes.sublist(4, 6).map(h).join()}'
        '-${bytes.sublist(6, 8).map(h).join()}'
        '-${bytes.sublist(8, 10).map(h).join()}'
        '-${bytes.sublist(10, 16).map(h).join()}';
  }
}
