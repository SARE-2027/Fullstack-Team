import 'package:equatable/equatable.dart';
import '../../../../core/utils/money.dart';

// ---------------------------------------------------------------------------
// Backend Enum Representations (Section 5.4 — dual int & string JSON parsing)
// ---------------------------------------------------------------------------

enum SessionStatusX { open, closed, abandoned }

SessionStatusX parseSessionStatus(dynamic raw) {
  if (raw is int) {
    switch (raw) {
      case 0:
        return SessionStatusX.open;
      case 1:
        return SessionStatusX.closed;
      case 2:
        return SessionStatusX.abandoned;
    }
  }
  switch (raw?.toString().toLowerCase()) {
    case 'closed':
    case '1':
      return SessionStatusX.closed;
    case 'abandoned':
    case '2':
      return SessionStatusX.abandoned;
    case 'open':
    case '0':
    default:
      return SessionStatusX.open;
  }
}

enum CartItemActionX { scan, enter, exit, cancelScan }

extension CartItemActionWire on CartItemActionX {
  int get wireValue => index; // 0=Scan, 1=Enter, 2=Exit, 3=CancelScan
}

enum CartItemSourceX { vision, scanner, manual }

extension CartItemSourceWire on CartItemSourceX {
  int get wireValue => index; // 0=Vision, 1=Scanner, 2=Manual
  String get label {
    switch (this) {
      case CartItemSourceX.vision:
        return 'Vision';
      case CartItemSourceX.scanner:
        return 'Scanner';
      case CartItemSourceX.manual:
        return 'Manual';
    }
  }
}

CartItemSourceX parseCartItemSource(dynamic raw) {
  if (raw is int) {
    switch (raw) {
      case 0:
        return CartItemSourceX.vision;
      case 1:
        return CartItemSourceX.scanner;
      case 2:
        return CartItemSourceX.manual;
    }
  }
  switch (raw?.toString().toLowerCase()) {
    case 'vision':
    case '0':
      return CartItemSourceX.vision;
    case 'manual':
    case '2':
      return CartItemSourceX.manual;
    case 'scanner':
    case '1':
    default:
      return CartItemSourceX.scanner;
  }
}

enum BasketPresenceX { unconfirmed, inside, outside }

extension BasketPresenceWire on BasketPresenceX {
  int get wireValue => index; // 0=Unconfirmed, 1=Inside, 2=Outside
}

BasketPresenceX parseBasketPresence(dynamic raw) {
  if (raw is int) {
    switch (raw) {
      case 0:
        return BasketPresenceX.unconfirmed;
      case 1:
        return BasketPresenceX.inside;
      case 2:
        return BasketPresenceX.outside;
    }
  }
  switch (raw?.toString().toLowerCase()) {
    case 'unconfirmed':
    case '0':
      return BasketPresenceX.unconfirmed;
    case 'outside':
    case '2':
      return BasketPresenceX.outside;
    case 'inside':
    case '1':
    default:
      return BasketPresenceX.inside;
  }
}

enum BasketStateX { verified, pending, needsStaff, auditing }

extension BasketStateWire on BasketStateX {
  int get wireValue => index; // 0=Verified, 1=Pending, 2=NeedsStaff, 3=Auditing
}

BasketStateX parseBasketState(dynamic raw) {
  if (raw is int) {
    switch (raw) {
      case 0:
        return BasketStateX.verified;
      case 1:
        return BasketStateX.pending;
      case 2:
        return BasketStateX.needsStaff;
      case 3:
        return BasketStateX.auditing;
    }
  }
  switch (raw?.toString().toLowerCase()) {
    case 'pending':
    case '1':
      return BasketStateX.pending;
    case 'needsstaff':
    case 'needs_staff':
    case '2':
      return BasketStateX.needsStaff;
    case 'auditing':
    case '3':
      return BasketStateX.auditing;
    case 'verified':
    case '0':
    default:
      return BasketStateX.verified;
  }
}

enum PaymentPurposeX { sessionCheckout, walletTopUp }

PaymentPurposeX parsePaymentPurpose(dynamic raw) {
  if (raw is int) {
    return raw == 1 ? PaymentPurposeX.walletTopUp : PaymentPurposeX.sessionCheckout;
  }
  final s = raw?.toString().toLowerCase();
  if (s == '1' || s == 'wallettopup' || s == 'wallet_top_up') {
    return PaymentPurposeX.walletTopUp;
  }
  return PaymentPurposeX.sessionCheckout;
}

enum PaymentStatusX {
  pending,
  succeeded,
  failed,
  cancelled,
  expired,
  needsReview,
  refunded,
}

PaymentStatusX parsePaymentStatus(dynamic raw) {
  if (raw is int) {
    if (raw >= 0 && raw < PaymentStatusX.values.length) {
      return PaymentStatusX.values[raw];
    }
  }
  switch (raw?.toString().toLowerCase()) {
    case '1':
    case 'succeeded':
      return PaymentStatusX.succeeded;
    case '2':
    case 'failed':
      return PaymentStatusX.failed;
    case '3':
    case 'cancelled':
      return PaymentStatusX.cancelled;
    case '4':
    case 'expired':
      return PaymentStatusX.expired;
    case '5':
    case 'needsreview':
    case 'needs_review':
      return PaymentStatusX.needsReview;
    case '6':
    case 'refunded':
      return PaymentStatusX.refunded;
    case '0':
    case 'pending':
    default:
      return PaymentStatusX.pending;
  }
}

enum PaymentActionTypeX { none, qrUrl, cashierCode, transferInstructions }

PaymentActionTypeX parsePaymentActionType(dynamic raw) {
  if (raw is int) {
    if (raw >= 0 && raw < PaymentActionTypeX.values.length) {
      return PaymentActionTypeX.values[raw];
    }
  }
  switch (raw?.toString().toLowerCase()) {
    case '1':
    case 'qrurl':
    case 'qr_url':
      return PaymentActionTypeX.qrUrl;
    case '2':
    case 'cashiercode':
    case 'cashier_code':
      return PaymentActionTypeX.cashierCode;
    case '3':
    case 'transferinstructions':
    case 'transfer_instructions':
      return PaymentActionTypeX.transferInstructions;
    case '0':
    case 'none':
    default:
      return PaymentActionTypeX.none;
  }
}

enum PaymentVerificationSourceX {
  none,
  instant,
  cashierManual,
  transferAutoMatch,
  webhook,
  mockSimulation,
}

PaymentVerificationSourceX parsePaymentVerificationSource(dynamic raw) {
  if (raw is int) {
    if (raw >= 0 && raw < PaymentVerificationSourceX.values.length) {
      return PaymentVerificationSourceX.values[raw];
    }
  }
  switch (raw?.toString().toLowerCase()) {
    case '1':
    case 'instant':
      return PaymentVerificationSourceX.instant;
    case '2':
    case 'cashiermanual':
      return PaymentVerificationSourceX.cashierManual;
    case '3':
    case 'transferautomatch':
      return PaymentVerificationSourceX.transferAutoMatch;
    case '4':
    case 'webhook':
      return PaymentVerificationSourceX.webhook;
    case '5':
    case 'mocksimulation':
      return PaymentVerificationSourceX.mockSimulation;
    case '0':
    case 'none':
    default:
      return PaymentVerificationSourceX.none;
  }
}

// ---------------------------------------------------------------------------
// Helpers for JSON parsing & .NET Ticks comparison
// ---------------------------------------------------------------------------

int? _readIntNullable(Map<String, dynamic> json, String camel, String pascal) {
  final val = json[camel] ?? json[pascal];
  if (val == null) return null;
  if (val is int) return val;
  if (val is num) return val.toInt();
  return int.tryParse(val.toString());
}

int _readInt(Map<String, dynamic> json, String camel, String pascal, [int fallback = 0]) {
  return _readIntNullable(json, camel, pascal) ?? fallback;
}

double _readDouble(Map<String, dynamic> json, String camel, String pascal, [double fallback = 0.0]) {
  final val = json[camel] ?? json[pascal];
  if (val == null) return fallback;
  if (val is num) return val.toDouble();
  return double.tryParse(val.toString()) ?? fallback;
}

bool? _readBoolNullable(Map<String, dynamic> json, String camel, String pascal) {
  final val = json[camel] ?? json[pascal];
  if (val == null) return null;
  if (val is bool) return val;
  final s = val.toString().toLowerCase();
  if (s == 'true') return true;
  if (s == 'false') return false;
  return null;
}

DateTime _readDate(Map<String, dynamic> json, String camel, String pascal, [DateTime? fallback]) {
  final val = json[camel] ?? json[pascal];
  if (val != null) {
    final parsed = DateTime.tryParse(val.toString());
    if (parsed != null) return parsed.toUtc();
  }
  return fallback ?? DateTime.now().toUtc();
}

DateTime? _readDateNullable(Map<String, dynamic> json, String camel, String pascal) {
  final val = json[camel] ?? json[pascal];
  if (val == null) return null;
  return DateTime.tryParse(val.toString())?.toUtc();
}

String? _readStringNullable(Map<String, dynamic> json, String camel, String pascal) {
  final val = json[camel] ?? json[pascal];
  if (val == null) return null;
  final s = val.toString();
  return s;
}

String _readString(Map<String, dynamic> json, String camel, String pascal, [String fallback = '']) {
  return _readStringNullable(json, camel, pascal) ?? fallback;
}

/// Converts a UTC [DateTime] into an equivalent .NET `DateTime.Ticks` string.
String dateTimeToDotNetTicks(DateTime dt) {
  const unixEpochTicks = 621355968000000000; // 1970-01-01T00:00:00Z in 100ns ticks
  final utcMicros = BigInt.from(dt.toUtc().microsecondsSinceEpoch);
  return (BigInt.from(unixEpochTicks) + utcMicros * BigInt.from(10)).toString();
}

// ---------------------------------------------------------------------------
// Core Session & Cart Summary Models
// ---------------------------------------------------------------------------

/// Mirrors `CartSummaryResponse` from `SARE.Application/DTOs/Cart/CartSummaryResponse.cs`
class SessionSummary extends Equatable {
  SessionSummary({
    required this.sessionId,
    required this.cartId,
    this.userId,
    this.userName,
    this.nfcUid,
    required this.status,
    required this.totalMinor,
    required this.itemsCount,
    required this.startedAt,
    required List<SessionItem> items,
    required this.updatedAt,
    String? version,
    this.closedAt,
    this.closedByUserId,
    this.closeReason,
    this.lastMovementSequence = 0,
    this.basketWeightG,
    this.expectedBasketWeightG,
    List<CartMovementResponse> pendingMovements = const [],
    this.pendingWeightG = 0,
    this.pendingWeightUncertaintyG = 0,
    this.staffRequestedAt,
    this.staffRequestReason,
    this.audit,
    this.basketState = BasketStateX.verified,
    List<CartExitChoice> exitChoices = const [],
    this.currentExitMovementId,
    this.unconfirmedExitWeightG = 0,
    bool? canCheckout,
    this.activePayment,
    this.lastPayment,
    this.isOfflineMode = false,
  })  : items = List<SessionItem>.unmodifiable(items),
        pendingMovements = List<CartMovementResponse>.unmodifiable(pendingMovements),
        exitChoices = List<CartExitChoice>.unmodifiable(exitChoices),
        version = (version != null && version.isNotEmpty)
            ? version
            : dateTimeToDotNetTicks(updatedAt),
        _explicitCanCheckout = canCheckout;

  final String sessionId;
  final String cartId;
  final String? userId;
  final String? userName;
  final String? nfcUid;
  final SessionStatusX status;
  final int totalMinor;
  final int itemsCount;
  final DateTime startedAt;
  final List<SessionItem> items;
  final DateTime updatedAt;

  /// .NET `UpdatedAt.Ticks` string (100ns resolution) preserved for `BigInt` comparison.
  final String version;
  final DateTime? closedAt;
  final String? closedByUserId;
  final String? closeReason;
  final int lastMovementSequence;
  final int? basketWeightG;
  final int? expectedBasketWeightG;
  final List<CartMovementResponse> pendingMovements;
  final int pendingWeightG;
  final int pendingWeightUncertaintyG;
  final DateTime? staffRequestedAt;
  final String? staffRequestReason;
  final CartAudit? audit;
  final BasketStateX basketState;
  final List<CartExitChoice> exitChoices;
  final String? currentExitMovementId;
  final int unconfirmedExitWeightG;
  final bool? _explicitCanCheckout;
  final SessionPaymentSummary? activePayment;
  final SessionPaymentSummary? lastPayment;
  final bool isOfflineMode;

  static BigInt parseTicks(String? rawVersion) {
    if (rawVersion == null || rawVersion.trim().isEmpty) return BigInt.zero;
    return BigInt.tryParse(rawVersion.trim()) ?? BigInt.zero;
  }

  /// Returns `true` when [incomingVersion] is strictly newer than [currentVersion]
  /// using exact `BigInt` `.NET Ticks` comparison.
  static bool isNewerVersion(String incomingVersion, String currentVersion) {
    return parseTicks(incomingVersion) > parseTicks(currentVersion);
  }

  bool get isOpen => status == SessionStatusX.open;

  bool get isPaid => closeReason?.toLowerCase() == 'paid';

  bool get isMember =>
      (userName != null && userName!.isNotEmpty) ||
      (nfcUid != null && nfcUid!.isNotEmpty);

  int? get computedExpectedBasketWeightG {
    if (expectedBasketWeightG != null) return expectedBasketWeightG;
    final insideItems =
        items.where((i) => i.basketPresence == BasketPresenceX.inside);
    if (insideItems.any((i) => i.expectedWeightG == null)) return null;
    return insideItems.fold<int>(0, (sum, i) => sum + i.lineExpectedWeightG);
  }

  int get totalExpectedWeightG =>
      computedExpectedBasketWeightG ??
      items.fold<int>(0, (sum, item) => sum + item.lineExpectedWeightG);

  bool get canCheckout {
    if (_explicitCanCheckout != null) return _explicitCanCheckout;
    if (!isOpen) return false;
    if (basketState != BasketStateX.verified) return false;
    if (pendingWeightG != 0 || pendingMovements.isNotEmpty) return false;
    if (items.any((i) => i.hasPendingRemoval)) return false;
    if (!isOfflineMode && computedExpectedBasketWeightG == null) return false;
    return true;
  }

  bool get hasAnyPendingRemoval => items.any((i) => i.hasPendingRemoval);

  /// Coalesces multiple raw unit items with the same barcode/variantId into a
  /// single [SessionItem] card with aggregated [SessionItem.quantity],
  /// [SessionItem.mergedIds], and [SessionItem.pendingRemovalIds].
  static List<SessionItem> coalesceItems(List<SessionItem> rawItems) {
    if (rawItems.length <= 1) {
      return rawItems
          .map((item) => item.copyWith(
                mergedIds: item.effectiveIds,
                pendingRemovalIds: item.effectivePendingRemovalIds,
              ))
          .toList(growable: false);
    }
    final byKey = <String, SessionItem>{};
    for (final item in rawItems) {
      final key = item.barcode.isNotEmpty ? item.barcode : item.variantId;
      if (key.isEmpty) {
        byKey[item.id] = item;
        continue;
      }
      final existing = byKey[key];
      if (existing == null) {
        byKey[key] = item.copyWith(
          mergedIds: item.effectiveIds,
          pendingRemovalIds: item.effectivePendingRemovalIds,
        );
      } else {
        final mergedIds = <String>[
          ...existing.effectiveIds,
          ...item.effectiveIds,
        ];
        final pendingIds = <String>{
          ...existing.effectivePendingRemovalIds,
          ...item.effectivePendingRemovalIds,
        }.toList(growable: false);
        byKey[key] = existing.copyWith(
          quantity: existing.quantity + item.quantity,
          mergedIds: mergedIds,
          pendingRemovalIds: pendingIds,
          removalRequestedAt:
              existing.removalRequestedAt ?? item.removalRequestedAt,
          clearRemovalRequestedAt: pendingIds.isEmpty,
          addedAt: item.addedAt.isAfter(existing.addedAt)
              ? item.addedAt
              : existing.addedAt,
          expectedWeightG: existing.expectedWeightG ?? item.expectedWeightG,
        );
      }
    }
    return byKey.values.toList(growable: false);
  }

  SessionSummary copyWith({
    String? sessionId,
    String? cartId,
    String? userId,
    String? userName,
    String? nfcUid,
    SessionStatusX? status,
    int? totalMinor,
    int? itemsCount,
    DateTime? startedAt,
    List<SessionItem>? items,
    DateTime? updatedAt,
    String? version,
    DateTime? closedAt,
    String? closedByUserId,
    String? closeReason,
    int? lastMovementSequence,
    int? basketWeightG,
    int? expectedBasketWeightG,
    List<CartMovementResponse>? pendingMovements,
    int? pendingWeightG,
    int? pendingWeightUncertaintyG,
    DateTime? staffRequestedAt,
    String? staffRequestReason,
    CartAudit? audit,
    BasketStateX? basketState,
    List<CartExitChoice>? exitChoices,
    String? currentExitMovementId,
    int? unconfirmedExitWeightG,
    bool? canCheckout,
    SessionPaymentSummary? activePayment,
    SessionPaymentSummary? lastPayment,
    bool? isOfflineMode,
    bool clearActivePayment = false,
    bool clearStaffRequest = false,
  }) {
    final nextUpdatedAt = updatedAt ?? this.updatedAt;
    final nextVersion = version ??
        (updatedAt != null ? dateTimeToDotNetTicks(nextUpdatedAt) : this.version);
    return SessionSummary(
      sessionId: sessionId ?? this.sessionId,
      cartId: cartId ?? this.cartId,
      userId: userId ?? this.userId,
      userName: userName ?? this.userName,
      nfcUid: nfcUid ?? this.nfcUid,
      status: status ?? this.status,
      totalMinor: totalMinor ?? this.totalMinor,
      itemsCount: itemsCount ?? this.itemsCount,
      startedAt: startedAt ?? this.startedAt,
      items: items ?? this.items,
      updatedAt: nextUpdatedAt,
      version: nextVersion,
      closedAt: closedAt ?? this.closedAt,
      closedByUserId: closedByUserId ?? this.closedByUserId,
      closeReason: closeReason ?? this.closeReason,
      lastMovementSequence: lastMovementSequence ?? this.lastMovementSequence,
      basketWeightG: basketWeightG ?? this.basketWeightG,
      expectedBasketWeightG:
          expectedBasketWeightG ?? this.expectedBasketWeightG,
      pendingMovements: pendingMovements ?? this.pendingMovements,
      pendingWeightG: pendingWeightG ?? this.pendingWeightG,
      pendingWeightUncertaintyG:
          pendingWeightUncertaintyG ?? this.pendingWeightUncertaintyG,
      staffRequestedAt: clearStaffRequest
          ? null
          : (staffRequestedAt ?? this.staffRequestedAt),
      staffRequestReason: clearStaffRequest
          ? null
          : (staffRequestReason ?? this.staffRequestReason),
      audit: audit ?? this.audit,
      basketState: basketState ?? this.basketState,
      exitChoices: exitChoices ?? this.exitChoices,
      currentExitMovementId:
          currentExitMovementId ?? this.currentExitMovementId,
      unconfirmedExitWeightG:
          unconfirmedExitWeightG ?? this.unconfirmedExitWeightG,
      canCheckout: canCheckout ?? _explicitCanCheckout,
      activePayment:
          clearActivePayment ? null : (activePayment ?? this.activePayment),
      lastPayment: lastPayment ?? this.lastPayment,
      isOfflineMode: isOfflineMode ?? this.isOfflineMode,
    );
  }

  factory SessionSummary.fromJson(
    Map<String, dynamic> json, {
    bool? isOfflineMode,
  }) {
    final startedAt = _readDate(json, 'startedAt', 'StartedAt');
    final updatedAt = _readDate(json, 'updatedAt', 'UpdatedAt', startedAt);
    final itemsRaw = (json['items'] ?? json['Items']) as List? ?? const [];
    final parsedItems = coalesceItems(
      itemsRaw
          .whereType<Map<String, dynamic>>()
          .map(SessionItem.fromJson)
          .toList(),
    );
    final totalUnits = parsedItems.fold<int>(0, (sum, i) => sum + i.quantity);

    final pendingRaw =
        (json['pendingMovements'] ?? json['PendingMovements']) as List? ??
            const [];
    final parsedPending = pendingRaw
        .whereType<Map<String, dynamic>>()
        .map(CartMovementResponse.fromJson)
        .toList();

    final choicesRaw =
        (json['exitChoices'] ?? json['ExitChoices']) as List? ?? const [];
    final parsedChoices = choicesRaw
        .whereType<Map<String, dynamic>>()
        .map(CartExitChoice.fromJson)
        .toList();

    final rawAudit = json['audit'] ?? json['Audit'];
    final rawActivePay = json['activePayment'] ?? json['ActivePayment'];
    final rawLastPay = json['lastPayment'] ?? json['LastPayment'];

    return SessionSummary(
      sessionId: _readString(json, 'sessionId', 'SessionId',
          _readString(json, 'id', 'Id')),
      cartId: _readString(json, 'cartId', 'CartId'),
      userId: _readStringNullable(json, 'userId', 'UserId'),
      userName: _readStringNullable(json, 'userName', 'UserName'),
      nfcUid: _readStringNullable(json, 'nfcUid', 'NfcUid'),
      status: parseSessionStatus(json['status'] ?? json['Status'] ?? 'open'),
      totalMinor: _readInt(json, 'totalMinor', 'TotalMinor'),
      itemsCount: _readInt(json, 'itemsCount', 'ItemsCount', totalUnits),
      startedAt: startedAt,
      items: parsedItems,
      updatedAt: updatedAt,
      version: _readStringNullable(json, 'version', 'Version'),
      closedAt: _readDateNullable(json, 'closedAt', 'ClosedAt'),
      closedByUserId:
          _readStringNullable(json, 'closedByUserId', 'ClosedByUserId'),
      closeReason: _readStringNullable(json, 'closeReason', 'CloseReason'),
      lastMovementSequence:
          _readInt(json, 'lastMovementSequence', 'LastMovementSequence'),
      basketWeightG: _readIntNullable(json, 'basketWeightG', 'BasketWeightG'),
      expectedBasketWeightG:
          _readIntNullable(json, 'expectedBasketWeightG', 'ExpectedBasketWeightG'),
      pendingMovements: parsedPending,
      pendingWeightG: _readInt(json, 'pendingWeightG', 'PendingWeightG'),
      pendingWeightUncertaintyG: _readInt(
          json, 'pendingWeightUncertaintyG', 'PendingWeightUncertaintyG'),
      staffRequestedAt:
          _readDateNullable(json, 'staffRequestedAt', 'StaffRequestedAt'),
      staffRequestReason:
          _readStringNullable(json, 'staffRequestReason', 'StaffRequestReason'),
      audit: rawAudit is Map<String, dynamic>
          ? CartAudit.fromJson(rawAudit)
          : null,
      basketState: parseBasketState(json['basketState'] ?? json['BasketState']),
      exitChoices: parsedChoices,
      currentExitMovementId: _readStringNullable(
          json, 'currentExitMovementId', 'CurrentExitMovementId'),
      unconfirmedExitWeightG:
          _readInt(json, 'unconfirmedExitWeightG', 'UnconfirmedExitWeightG'),
      canCheckout: _readBoolNullable(json, 'canCheckout', 'CanCheckout'),
      activePayment: rawActivePay is Map<String, dynamic>
          ? SessionPaymentSummary.fromJson(rawActivePay)
          : null,
      lastPayment: rawLastPay is Map<String, dynamic>
          ? SessionPaymentSummary.fromJson(rawLastPay)
          : null,
      isOfflineMode: isOfflineMode ??
          (_readBoolNullable(json, 'isOfflineMode', 'IsOfflineMode') ?? false),
    );
  }

  Map<String, dynamic> toJson() {
    // Expand coalesced units back to individual unit JSONs so snapshot reload
    // via fromJson() preserves exact mergedIds & per-unit pendingRemovalIds.
    final expandedItems = <Map<String, dynamic>>[];
    for (final item in items) {
      final ids = item.effectiveIds;
      final pendingSet = item.effectivePendingRemovalIds.toSet();
      for (final unitId in ids) {
        expandedItems.add(item
            .copyWith(
              id: unitId,
              quantity: 1,
              mergedIds: [unitId],
              pendingRemovalIds: pendingSet.contains(unitId) ? [unitId] : const [],
              removalRequestedAt: pendingSet.contains(unitId)
                  ? (item.removalRequestedAt ?? updatedAt)
                  : null,
              clearRemovalRequestedAt: !pendingSet.contains(unitId),
            )
            .toJson());
      }
    }

    return {
      'sessionId': sessionId,
      'cartId': cartId,
      if (userId != null) 'userId': userId,
      if (userName != null) 'userName': userName,
      if (nfcUid != null) 'nfcUid': nfcUid,
      'status': status.name,
      'totalMinor': totalMinor,
      'itemsCount': itemsCount,
      'startedAt': startedAt.toUtc().toIso8601String(),
      'updatedAt': updatedAt.toUtc().toIso8601String(),
      'version': version,
      if (closedAt != null) 'closedAt': closedAt!.toUtc().toIso8601String(),
      if (closedByUserId != null) 'closedByUserId': closedByUserId,
      if (closeReason != null) 'closeReason': closeReason,
      'lastMovementSequence': lastMovementSequence,
      if (basketWeightG != null) 'basketWeightG': basketWeightG,
      if (expectedBasketWeightG != null)
        'expectedBasketWeightG': expectedBasketWeightG,
      'pendingMovements': pendingMovements.map((m) => m.toJson()).toList(),
      'pendingWeightG': pendingWeightG,
      'pendingWeightUncertaintyG': pendingWeightUncertaintyG,
      if (staffRequestedAt != null)
        'staffRequestedAt': staffRequestedAt!.toUtc().toIso8601String(),
      if (staffRequestReason != null) 'staffRequestReason': staffRequestReason,
      if (audit != null) 'audit': audit!.toJson(),
      'basketState': basketState.wireValue,
      'exitChoices': exitChoices.map((c) => c.toJson()).toList(),
      if (currentExitMovementId != null)
        'currentExitMovementId': currentExitMovementId,
      'unconfirmedExitWeightG': unconfirmedExitWeightG,
      'canCheckout': canCheckout,
      if (activePayment != null) 'activePayment': activePayment!.toJson(),
      if (lastPayment != null) 'lastPayment': lastPayment!.toJson(),
      'isOfflineMode': isOfflineMode,
      'items': expandedItems,
    };
  }

  String totalLabel(String localeCode, {String symbol = ''}) =>
      Money.formatMinor(totalMinor, localeCode, symbol: symbol);

  @override
  List<Object?> get props => [
        sessionId,
        cartId,
        userId,
        userName,
        nfcUid,
        status,
        totalMinor,
        itemsCount,
        startedAt,
        items,
        updatedAt,
        version,
        closedAt,
        closedByUserId,
        closeReason,
        lastMovementSequence,
        basketWeightG,
        expectedBasketWeightG,
        pendingMovements,
        pendingWeightG,
        pendingWeightUncertaintyG,
        staffRequestedAt,
        staffRequestReason,
        audit,
        basketState,
        exitChoices,
        currentExitMovementId,
        unconfirmedExitWeightG,
        _explicitCanCheckout,
        activePayment,
        lastPayment,
        isOfflineMode,
      ];
}

class SessionItem extends Equatable {
  const SessionItem({
    required this.id,
    required this.variantId,
    required this.productId,
    required this.barcode,
    required this.nameAr,
    required this.nameEn,
    this.imageUrl,
    required this.unitPriceMinor,
    this.expectedWeightG,
    required this.source,
    required this.addedAt,
    this.basketPresence = BasketPresenceX.inside,
    this.removalRequestedAt,
    this.weightTolerancePercent = 3.0,
    this.quantity = 1,
    this.mergedIds = const [],
    this.pendingRemovalIds = const [],
  });

  final String id;
  final String variantId;
  final String productId;
  final String barcode;
  final String nameAr;
  final String nameEn;
  final String? imageUrl;
  final int unitPriceMinor;
  final int? expectedWeightG;
  final CartItemSourceX source;
  final DateTime addedAt;
  final BasketPresenceX basketPresence;
  final DateTime? removalRequestedAt;
  final double weightTolerancePercent;
  final int quantity;
  final List<String> mergedIds;
  final List<String> pendingRemovalIds;

  int get lineTotalMinor => unitPriceMinor * quantity;
  int get lineExpectedWeightG => (expectedWeightG ?? 0) * quantity;
  List<String> get effectiveIds => mergedIds.isEmpty ? [id] : mergedIds;

  List<String> get effectivePendingRemovalIds {
    if (pendingRemovalIds.isNotEmpty) return pendingRemovalIds;
    if (removalRequestedAt != null && id.isNotEmpty) return [id];
    return const [];
  }

  int get pendingRemovalCount => effectivePendingRemovalIds.length;
  bool get hasPendingRemoval => effectivePendingRemovalIds.isNotEmpty;

  List<String> get nonPendingIds {
    final pendingSet = effectivePendingRemovalIds.toSet();
    return effectiveIds
        .where((unitId) => !pendingSet.contains(unitId))
        .toList(growable: false);
  }

  bool get allPendingRemoval =>
      effectiveIds.isNotEmpty && nonPendingIds.isEmpty;

  String displayName(String localeCode) => localeCode == 'ar' ? nameAr : nameEn;

  SessionItem copyWith({
    String? id,
    String? variantId,
    String? productId,
    String? barcode,
    String? nameAr,
    String? nameEn,
    String? imageUrl,
    int? unitPriceMinor,
    int? expectedWeightG,
    CartItemSourceX? source,
    DateTime? addedAt,
    BasketPresenceX? basketPresence,
    DateTime? removalRequestedAt,
    bool clearRemovalRequestedAt = false,
    double? weightTolerancePercent,
    int? quantity,
    List<String>? mergedIds,
    List<String>? pendingRemovalIds,
  }) {
    return SessionItem(
      id: id ?? this.id,
      variantId: variantId ?? this.variantId,
      productId: productId ?? this.productId,
      barcode: barcode ?? this.barcode,
      nameAr: nameAr ?? this.nameAr,
      nameEn: nameEn ?? this.nameEn,
      imageUrl: imageUrl ?? this.imageUrl,
      unitPriceMinor: unitPriceMinor ?? this.unitPriceMinor,
      expectedWeightG: expectedWeightG ?? this.expectedWeightG,
      source: source ?? this.source,
      addedAt: addedAt ?? this.addedAt,
      basketPresence: basketPresence ?? this.basketPresence,
      removalRequestedAt: clearRemovalRequestedAt
          ? null
          : (removalRequestedAt ?? this.removalRequestedAt),
      weightTolerancePercent:
          weightTolerancePercent ?? this.weightTolerancePercent,
      quantity: quantity ?? this.quantity,
      mergedIds: mergedIds ?? this.mergedIds,
      pendingRemovalIds: pendingRemovalIds ?? this.pendingRemovalIds,
    );
  }

  factory SessionItem.fromJson(Map<String, dynamic> json) {
    final itemId = _readString(json, 'id', 'Id');
    final qty = _readInt(json, 'quantity', 'Quantity', 1);
    final removalAt =
        _readDateNullable(json, 'removalRequestedAt', 'RemovalRequestedAt');
    return SessionItem(
      id: itemId,
      variantId: _readString(json, 'variantId', 'VariantId'),
      productId: _readString(json, 'productId', 'ProductId'),
      barcode: _readString(json, 'barcode', 'Barcode'),
      nameAr: _readString(json, 'nameAr', 'NameAr'),
      nameEn: _readString(json, 'nameEn', 'NameEn'),
      imageUrl: _readStringNullable(json, 'imageUrl', 'ImageUrl'),
      unitPriceMinor: _readInt(json, 'unitPriceMinor', 'UnitPriceMinor'),
      expectedWeightG:
          _readIntNullable(json, 'expectedWeightG', 'ExpectedWeightG'),
      source: parseCartItemSource(json['source'] ?? json['Source'] ?? 1),
      addedAt: _readDate(json, 'addedAt', 'AddedAt'),
      basketPresence: parseBasketPresence(
          json['basketPresence'] ?? json['BasketPresence'] ?? 1),
      removalRequestedAt: removalAt,
      weightTolerancePercent: _readDouble(
          json, 'weightTolerancePercent', 'WeightTolerancePercent', 3.0),
      quantity: qty < 1 ? 1 : qty,
      mergedIds: itemId.isEmpty ? const [] : [itemId],
      pendingRemovalIds:
          (removalAt != null && itemId.isNotEmpty) ? [itemId] : const [],
    );
  }

  Map<String, dynamic> toJson() => {
        'id': id,
        'variantId': variantId,
        'productId': productId,
        'barcode': barcode,
        'nameAr': nameAr,
        'nameEn': nameEn,
        if (imageUrl != null) 'imageUrl': imageUrl,
        'unitPriceMinor': unitPriceMinor,
        if (expectedWeightG != null) 'expectedWeightG': expectedWeightG,
        'source': source.wireValue,
        'addedAt': addedAt.toUtc().toIso8601String(),
        'basketPresence': basketPresence.wireValue,
        if (removalRequestedAt != null)
          'removalRequestedAt': removalRequestedAt!.toUtc().toIso8601String(),
        'weightTolerancePercent': weightTolerancePercent,
        'quantity': quantity,
      };

  @override
  List<Object?> get props => [
        id,
        variantId,
        productId,
        barcode,
        nameAr,
        nameEn,
        imageUrl,
        unitPriceMinor,
        expectedWeightG,
        source,
        addedAt,
        basketPresence,
        removalRequestedAt,
        weightTolerancePercent,
        quantity,
        mergedIds,
        pendingRemovalIds,
      ];
}

// ---------------------------------------------------------------------------
// Movement, Exit Queue & Audit DTOs
// ---------------------------------------------------------------------------

class BasketWeightDto extends Equatable {
  const BasketWeightDto({
    required this.beforeG,
    required this.afterG,
    this.isStable = true,
  });

  final int beforeG;
  final int afterG;
  final bool isStable;

  Map<String, dynamic> toJson() => {
        'beforeG': beforeG,
        'afterG': afterG,
        'isStable': isStable,
      };

  @override
  List<Object?> get props => [beforeG, afterG, isStable];
}

class CartMovementItemRequest extends Equatable {
  const CartMovementItemRequest({
    required this.action,
    this.barcode,
    this.source = CartItemSourceX.scanner,
    this.confidence,
    this.sessionItemId,
    this.trackId,
    this.cameraId,
  });

  final CartItemActionX action;
  final String? barcode;
  final CartItemSourceX source;
  final double? confidence;
  final String? sessionItemId;
  final String? trackId;
  final String? cameraId;

  Map<String, dynamic> toJson() => {
        'action': action.wireValue,
        if (barcode != null) 'barcode': barcode,
        'source': source.wireValue,
        if (confidence != null) 'confidence': confidence,
        if (sessionItemId != null) 'sessionItemId': sessionItemId,
        if (trackId != null) 'trackId': trackId,
        if (cameraId != null) 'cameraId': cameraId,
      };

  @override
  List<Object?> get props => [
        action,
        barcode,
        source,
        confidence,
        sessionItemId,
        trackId,
        cameraId,
      ];
}

class CartMovementRequest extends Equatable {
  const CartMovementRequest({
    required this.eventId,
    required this.movementId,
    required this.sequence,
    required this.deviceBootId,
    required this.startedAtUtc,
    required this.endedAtUtc,
    required this.items,
    this.weight,
    this.isComplete = true,
    this.modelVersion,
    this.auditId,
  });

  final String eventId;
  final String movementId;
  final int sequence;
  final String deviceBootId;
  final DateTime startedAtUtc;
  final DateTime endedAtUtc;
  final List<CartMovementItemRequest> items;
  final BasketWeightDto? weight;
  final bool isComplete;
  final String? modelVersion;
  final String? auditId;

  Map<String, dynamic> toJson() => {
        'eventId': eventId,
        'movementId': movementId,
        'sequence': sequence,
        'deviceBootId': deviceBootId,
        'startedAtUtc': startedAtUtc.toUtc().toIso8601String(),
        'endedAtUtc': endedAtUtc.toUtc().toIso8601String(),
        'items': items.map((i) => i.toJson()).toList(),
        if (weight != null) 'weight': weight!.toJson(),
        'isComplete': isComplete,
        if (modelVersion != null) 'modelVersion': modelVersion,
        if (auditId != null) 'auditId': auditId,
      };

  @override
  List<Object?> get props => [
        eventId,
        movementId,
        sequence,
        deviceBootId,
        startedAtUtc,
        endedAtUtc,
        items,
        weight,
        isComplete,
        modelVersion,
        auditId,
      ];
}

class CartMovementItemResponse extends Equatable {
  const CartMovementItemResponse({
    required this.itemId,
    required this.action,
    this.barcode,
    this.variantId,
    this.sessionItemId,
    required this.outcome,
    required this.effect,
    this.reasonCode,
    required this.source,
    this.confidence,
    this.trackId,
    this.cameraId,
    this.expectedWeightG,
    this.unitPriceMinor,
    this.targetSessionItemId,
    this.position = 0,
  });

  final String itemId;
  final String action;
  final String? barcode;
  final String? variantId;
  final String? sessionItemId;
  final String outcome;
  final String effect;
  final String? reasonCode;
  final CartItemSourceX source;
  final double? confidence;
  final String? trackId;
  final String? cameraId;
  final int? expectedWeightG;
  final int? unitPriceMinor;
  final String? targetSessionItemId;
  final int position;

  factory CartMovementItemResponse.fromJson(Map<String, dynamic> json) {
    return CartMovementItemResponse(
      itemId: _readString(json, 'itemId', 'ItemId'),
      action: _readString(json, 'action', 'Action'),
      barcode: _readStringNullable(json, 'barcode', 'Barcode'),
      variantId: _readStringNullable(json, 'variantId', 'VariantId'),
      sessionItemId:
          _readStringNullable(json, 'sessionItemId', 'SessionItemId'),
      outcome: _readString(json, 'outcome', 'Outcome'),
      effect: _readString(json, 'effect', 'Effect'),
      reasonCode: _readStringNullable(json, 'reasonCode', 'ReasonCode'),
      source: parseCartItemSource(json['source'] ?? json['Source'] ?? 1),
      confidence: (json['confidence'] ?? json['Confidence']) is num
          ? ((json['confidence'] ?? json['Confidence']) as num).toDouble()
          : null,
      trackId: _readStringNullable(json, 'trackId', 'TrackId'),
      cameraId: _readStringNullable(json, 'cameraId', 'CameraId'),
      expectedWeightG:
          _readIntNullable(json, 'expectedWeightG', 'ExpectedWeightG'),
      unitPriceMinor:
          _readIntNullable(json, 'unitPriceMinor', 'UnitPriceMinor'),
      targetSessionItemId: _readStringNullable(
          json, 'targetSessionItemId', 'TargetSessionItemId'),
      position: _readInt(json, 'position', 'Position'),
    );
  }

  Map<String, dynamic> toJson() => {
        'itemId': itemId,
        'action': action,
        if (barcode != null) 'barcode': barcode,
        if (variantId != null) 'variantId': variantId,
        if (sessionItemId != null) 'sessionItemId': sessionItemId,
        'outcome': outcome,
        'effect': effect,
        if (reasonCode != null) 'reasonCode': reasonCode,
        'source': source.wireValue,
        if (confidence != null) 'confidence': confidence,
        if (trackId != null) 'trackId': trackId,
        if (cameraId != null) 'cameraId': cameraId,
        if (expectedWeightG != null) 'expectedWeightG': expectedWeightG,
        if (unitPriceMinor != null) 'unitPriceMinor': unitPriceMinor,
        if (targetSessionItemId != null)
          'targetSessionItemId': targetSessionItemId,
        'position': position,
      };

  @override
  List<Object?> get props => [
        itemId,
        action,
        barcode,
        variantId,
        sessionItemId,
        outcome,
        effect,
        reasonCode,
        source,
        confidence,
        trackId,
        cameraId,
        expectedWeightG,
        unitPriceMinor,
        targetSessionItemId,
        position,
      ];
}

class CartMovementResponse extends Equatable {
  const CartMovementResponse({
    required this.movementId,
    required this.status,
    this.reasonCode,
    this.weightBeforeG,
    this.weightAfterG,
    required this.items,
    this.sequence = 0,
    this.deviceBootId = '',
    this.startedAtUtc,
    this.endedAtUtc,
    this.modelVersion,
    this.pendingWeightBeforeG = 0,
    this.pendingWeightAfterG = 0,
    this.unconfirmedExitWeightG,
    this.relatedMovementId,
    this.resolvedByMovementId,
    this.confirmedByCustomer = false,
    this.auditId,
  });

  final String movementId;
  final String status;
  final String? reasonCode;
  final int? weightBeforeG;
  final int? weightAfterG;
  final List<CartMovementItemResponse> items;
  final int sequence;
  final String deviceBootId;
  final DateTime? startedAtUtc;
  final DateTime? endedAtUtc;
  final String? modelVersion;
  final int pendingWeightBeforeG;
  final int pendingWeightAfterG;
  final int? unconfirmedExitWeightG;
  final String? relatedMovementId;
  final String? resolvedByMovementId;
  final bool confirmedByCustomer;
  final String? auditId;

  factory CartMovementResponse.fromJson(Map<String, dynamic> json) {
    final itemsRaw = (json['items'] ?? json['Items']) as List? ?? const [];
    return CartMovementResponse(
      movementId: _readString(json, 'movementId', 'MovementId'),
      status: _readString(json, 'status', 'Status'),
      reasonCode: _readStringNullable(json, 'reasonCode', 'ReasonCode'),
      weightBeforeG: _readIntNullable(json, 'weightBeforeG', 'WeightBeforeG'),
      weightAfterG: _readIntNullable(json, 'weightAfterG', 'WeightAfterG'),
      items: itemsRaw
          .whereType<Map<String, dynamic>>()
          .map(CartMovementItemResponse.fromJson)
          .toList(),
      sequence: _readInt(json, 'sequence', 'Sequence'),
      deviceBootId: _readString(json, 'deviceBootId', 'DeviceBootId'),
      startedAtUtc: _readDateNullable(json, 'startedAtUtc', 'StartedAtUtc'),
      endedAtUtc: _readDateNullable(json, 'endedAtUtc', 'EndedAtUtc'),
      modelVersion: _readStringNullable(json, 'modelVersion', 'ModelVersion'),
      pendingWeightBeforeG:
          _readInt(json, 'pendingWeightBeforeG', 'PendingWeightBeforeG'),
      pendingWeightAfterG:
          _readInt(json, 'pendingWeightAfterG', 'PendingWeightAfterG'),
      unconfirmedExitWeightG: _readIntNullable(
          json, 'unconfirmedExitWeightG', 'UnconfirmedExitWeightG'),
      relatedMovementId:
          _readStringNullable(json, 'relatedMovementId', 'RelatedMovementId'),
      resolvedByMovementId: _readStringNullable(
          json, 'resolvedByMovementId', 'ResolvedByMovementId'),
      confirmedByCustomer: _readBoolNullable(
              json, 'confirmedByCustomer', 'ConfirmedByCustomer') ??
          false,
      auditId: _readStringNullable(json, 'auditId', 'AuditId'),
    );
  }

  Map<String, dynamic> toJson() => {
        'movementId': movementId,
        'status': status,
        if (reasonCode != null) 'reasonCode': reasonCode,
        if (weightBeforeG != null) 'weightBeforeG': weightBeforeG,
        if (weightAfterG != null) 'weightAfterG': weightAfterG,
        'items': items.map((i) => i.toJson()).toList(),
        'sequence': sequence,
        'deviceBootId': deviceBootId,
        if (startedAtUtc != null)
          'startedAtUtc': startedAtUtc!.toUtc().toIso8601String(),
        if (endedAtUtc != null)
          'endedAtUtc': endedAtUtc!.toUtc().toIso8601String(),
        if (modelVersion != null) 'modelVersion': modelVersion,
        'pendingWeightBeforeG': pendingWeightBeforeG,
        'pendingWeightAfterG': pendingWeightAfterG,
        if (unconfirmedExitWeightG != null)
          'unconfirmedExitWeightG': unconfirmedExitWeightG,
        if (relatedMovementId != null) 'relatedMovementId': relatedMovementId,
        if (resolvedByMovementId != null)
          'resolvedByMovementId': resolvedByMovementId,
        'confirmedByCustomer': confirmedByCustomer,
        if (auditId != null) 'auditId': auditId,
      };

  @override
  List<Object?> get props => [
        movementId,
        status,
        reasonCode,
        weightBeforeG,
        weightAfterG,
        items,
        sequence,
        deviceBootId,
        startedAtUtc,
        endedAtUtc,
        modelVersion,
        pendingWeightBeforeG,
        pendingWeightAfterG,
        unconfirmedExitWeightG,
        relatedMovementId,
        resolvedByMovementId,
        confirmedByCustomer,
        auditId,
      ];
}

class CartMovementResult extends Equatable {
  const CartMovementResult({
    required this.eventId,
    required this.nextSequence,
    required this.movement,
    required this.session,
  });

  final String eventId;
  final int nextSequence;
  final CartMovementResponse movement;
  final SessionSummary session;

  factory CartMovementResult.fromJson(Map<String, dynamic> json) {
    final movJson =
        (json['movement'] ?? json['Movement']) as Map<String, dynamic>? ??
            const {};
    final sessJson =
        (json['session'] ?? json['Session']) as Map<String, dynamic>? ??
            const {};
    return CartMovementResult(
      eventId: _readString(json, 'eventId', 'EventId'),
      nextSequence: _readInt(json, 'nextSequence', 'NextSequence', 1),
      movement: CartMovementResponse.fromJson(movJson),
      session: SessionSummary.fromJson(sessJson),
    );
  }

  @override
  List<Object?> get props => [eventId, nextSequence, movement, session];
}

class CartExitChoice extends Equatable {
  const CartExitChoice({
    required this.sessionItemIds,
    required this.invoiceWeightG,
    required this.pendingWeightG,
  });

  final List<String> sessionItemIds;
  final int invoiceWeightG;
  final int pendingWeightG;

  factory CartExitChoice.fromJson(Map<String, dynamic> json) {
    final idsRaw =
        (json['sessionItemIds'] ?? json['SessionItemIds']) as List? ?? const [];
    return CartExitChoice(
      sessionItemIds: idsRaw.map((e) => e.toString()).toList(growable: false),
      invoiceWeightG: _readInt(json, 'invoiceWeightG', 'InvoiceWeightG'),
      pendingWeightG: _readInt(json, 'pendingWeightG', 'PendingWeightG'),
    );
  }

  Map<String, dynamic> toJson() => {
        'sessionItemIds': sessionItemIds,
        'invoiceWeightG': invoiceWeightG,
        'pendingWeightG': pendingWeightG,
      };

  @override
  List<Object?> get props => [sessionItemIds, invoiceWeightG, pendingWeightG];
}

class CartAuditItem extends Equatable {
  const CartAuditItem({
    required this.id,
    required this.variantId,
    required this.barcode,
    required this.nameAr,
    required this.nameEn,
    required this.unitPriceMinor,
    required this.expectedWeightG,
    required this.weightTolerancePercent,
  });

  final String id;
  final String variantId;
  final String barcode;
  final String nameAr;
  final String nameEn;
  final int unitPriceMinor;
  final int expectedWeightG;
  final double weightTolerancePercent;

  factory CartAuditItem.fromJson(Map<String, dynamic> json) {
    return CartAuditItem(
      id: _readString(json, 'id', 'Id'),
      variantId: _readString(json, 'variantId', 'VariantId'),
      barcode: _readString(json, 'barcode', 'Barcode'),
      nameAr: _readString(json, 'nameAr', 'NameAr'),
      nameEn: _readString(json, 'nameEn', 'NameEn'),
      unitPriceMinor: _readInt(json, 'unitPriceMinor', 'UnitPriceMinor'),
      expectedWeightG: _readInt(json, 'expectedWeightG', 'ExpectedWeightG'),
      weightTolerancePercent: _readDouble(
          json, 'weightTolerancePercent', 'WeightTolerancePercent', 3.0),
    );
  }

  Map<String, dynamic> toJson() => {
        'id': id,
        'variantId': variantId,
        'barcode': barcode,
        'nameAr': nameAr,
        'nameEn': nameEn,
        'unitPriceMinor': unitPriceMinor,
        'expectedWeightG': expectedWeightG,
        'weightTolerancePercent': weightTolerancePercent,
      };

  @override
  List<Object?> get props => [
        id,
        variantId,
        barcode,
        nameAr,
        nameEn,
        unitPriceMinor,
        expectedWeightG,
        weightTolerancePercent,
      ];
}

class CartAudit extends Equatable {
  const CartAudit({
    required this.id,
    required this.startedByUserId,
    required this.startedAtUtc,
    this.lastStableWeightG,
    required this.items,
  });

  final String id;
  final String startedByUserId;
  final DateTime startedAtUtc;
  final int? lastStableWeightG;
  final List<CartAuditItem> items;

  factory CartAudit.fromJson(Map<String, dynamic> json) {
    final rawItems = (json['items'] ?? json['Items']) as List? ?? const [];
    return CartAudit(
      id: _readString(json, 'id', 'Id'),
      startedByUserId:
          _readString(json, 'startedByUserId', 'StartedByUserId'),
      startedAtUtc: _readDate(json, 'startedAtUtc', 'StartedAtUtc'),
      lastStableWeightG:
          _readIntNullable(json, 'lastStableWeightG', 'LastStableWeightG'),
      items: rawItems
          .whereType<Map<String, dynamic>>()
          .map(CartAuditItem.fromJson)
          .toList(),
    );
  }

  Map<String, dynamic> toJson() => {
        'id': id,
        'startedByUserId': startedByUserId,
        'startedAtUtc': startedAtUtc.toUtc().toIso8601String(),
        if (lastStableWeightG != null) 'lastStableWeightG': lastStableWeightG,
        'items': items.map((i) => i.toJson()).toList(),
      };

  @override
  List<Object?> get props =>
      [id, startedByUserId, startedAtUtc, lastStableWeightG, items];
}

// ---------------------------------------------------------------------------
// Payment & Session Claim DTOs (Mirroring `PaymentDtos.cs`)
// ---------------------------------------------------------------------------

class PaymentMethodInfo extends Equatable {
  const PaymentMethodInfo({
    required this.code,
    required this.providerKey,
    required this.nameAr,
    required this.nameEn,
    this.descriptionAr,
    this.descriptionEn,
    this.iconKey,
    this.sortOrder = 100,
    this.requiresAuthenticatedUser = false,
    this.supportsKiosk = true,
    this.supportsMobile = true,
    this.supportsWalletTopUp = false,
    this.supportsTransferProof = false,
    this.isAsynchronous = false,
    this.minAmountMinor,
    this.maxAmountMinor,
    this.expiresInSeconds = 900,
    this.isEligibleForCurrentContext = true,
    this.ineligibleReason,
  });

  final String code;
  final String providerKey;
  final String nameAr;
  final String nameEn;
  final String? descriptionAr;
  final String? descriptionEn;
  final String? iconKey;
  final int sortOrder;
  final bool requiresAuthenticatedUser;
  final bool supportsKiosk;
  final bool supportsMobile;
  final bool supportsWalletTopUp;
  final bool supportsTransferProof;
  final bool isAsynchronous;
  final int? minAmountMinor;
  final int? maxAmountMinor;
  final int expiresInSeconds;
  final bool isEligibleForCurrentContext;
  final String? ineligibleReason;

  String displayName(String localeCode) => localeCode == 'ar' ? nameAr : nameEn;
  String? displayDescription(String localeCode) =>
      localeCode == 'ar' ? descriptionAr : descriptionEn;

  factory PaymentMethodInfo.fromJson(Map<String, dynamic> json) {
    return PaymentMethodInfo(
      code: _readString(json, 'code', 'Code'),
      providerKey: _readString(json, 'providerKey', 'ProviderKey'),
      nameAr: _readString(json, 'nameAr', 'NameAr'),
      nameEn: _readString(json, 'nameEn', 'NameEn'),
      descriptionAr:
          _readStringNullable(json, 'descriptionAr', 'DescriptionAr'),
      descriptionEn:
          _readStringNullable(json, 'descriptionEn', 'DescriptionEn'),
      iconKey: _readStringNullable(json, 'iconKey', 'IconKey'),
      sortOrder: _readInt(json, 'sortOrder', 'SortOrder', 100),
      requiresAuthenticatedUser: _readBoolNullable(
              json, 'requiresAuthenticatedUser', 'RequiresAuthenticatedUser') ??
          false,
      supportsKiosk:
          _readBoolNullable(json, 'supportsKiosk', 'SupportsKiosk') ?? true,
      supportsMobile:
          _readBoolNullable(json, 'supportsMobile', 'SupportsMobile') ?? true,
      supportsWalletTopUp: _readBoolNullable(
              json, 'supportsWalletTopUp', 'SupportsWalletTopUp') ??
          false,
      supportsTransferProof: _readBoolNullable(
              json, 'supportsTransferProof', 'SupportsTransferProof') ??
          false,
      isAsynchronous:
          _readBoolNullable(json, 'isAsynchronous', 'IsAsynchronous') ?? false,
      minAmountMinor:
          _readIntNullable(json, 'minAmountMinor', 'MinAmountMinor'),
      maxAmountMinor:
          _readIntNullable(json, 'maxAmountMinor', 'MaxAmountMinor'),
      expiresInSeconds:
          _readInt(json, 'expiresInSeconds', 'ExpiresInSeconds', 900),
      isEligibleForCurrentContext: _readBoolNullable(json,
              'isEligibleForCurrentContext', 'IsEligibleForCurrentContext') ??
          true,
      ineligibleReason:
          _readStringNullable(json, 'ineligibleReason', 'IneligibleReason'),
    );
  }

  @override
  List<Object?> get props => [
        code,
        providerKey,
        nameAr,
        nameEn,
        descriptionAr,
        descriptionEn,
        iconKey,
        sortOrder,
        requiresAuthenticatedUser,
        supportsKiosk,
        supportsMobile,
        supportsWalletTopUp,
        supportsTransferProof,
        isAsynchronous,
        minAmountMinor,
        maxAmountMinor,
        expiresInSeconds,
        isEligibleForCurrentContext,
        ineligibleReason,
      ];
}

class AvailablePaymentMethods extends Equatable {
  const AvailablePaymentMethods({
    this.currency = 'EGP',
    this.walletBalanceMinor,
    required this.methods,
  });

  final String currency;
  final int? walletBalanceMinor;
  final List<PaymentMethodInfo> methods;

  factory AvailablePaymentMethods.fromJson(Map<String, dynamic> json) {
    final raw = (json['methods'] ?? json['Methods']) as List? ?? const [];
    return AvailablePaymentMethods(
      currency: _readString(json, 'currency', 'Currency', 'EGP'),
      walletBalanceMinor:
          _readIntNullable(json, 'walletBalanceMinor', 'WalletBalanceMinor'),
      methods: raw
          .whereType<Map<String, dynamic>>()
          .map(PaymentMethodInfo.fromJson)
          .toList()
        ..sort((a, b) => a.sortOrder.compareTo(b.sortOrder)),
    );
  }

  @override
  List<Object?> get props => [currency, walletBalanceMinor, methods];
}

class SessionPaymentSummary extends Equatable {
  const SessionPaymentSummary({
    required this.paymentId,
    required this.paymentMethodCode,
    required this.providerKey,
    required this.amountMinor,
    this.currency = 'EGP',
    required this.status,
    this.referenceCode,
    this.actionType = PaymentActionTypeX.none,
    this.actionPayload,
    this.customerSubmittedAtUtc,
    this.receiptNumber,
    this.expiresAtUtc,
    required this.createdAtUtc,
    this.completedAtUtc,
  });

  final String paymentId;
  final String paymentMethodCode;
  final String providerKey;
  final int amountMinor;
  final String currency;
  final PaymentStatusX status;
  final String? referenceCode;
  final PaymentActionTypeX actionType;
  final String? actionPayload;
  final DateTime? customerSubmittedAtUtc;
  final String? receiptNumber;
  final DateTime? expiresAtUtc;
  final DateTime createdAtUtc;
  final DateTime? completedAtUtc;

  bool get isPending => status == PaymentStatusX.pending;
  bool get isSucceeded => status == PaymentStatusX.succeeded;

  factory SessionPaymentSummary.fromJson(Map<String, dynamic> json) {
    return SessionPaymentSummary(
      paymentId: _readString(json, 'paymentId', 'PaymentId',
          _readString(json, 'id', 'Id')),
      paymentMethodCode:
          _readString(json, 'paymentMethodCode', 'PaymentMethodCode'),
      providerKey: _readString(json, 'providerKey', 'ProviderKey'),
      amountMinor: _readInt(json, 'amountMinor', 'AmountMinor'),
      currency: _readString(json, 'currency', 'Currency', 'EGP'),
      status: parsePaymentStatus(json['status'] ?? json['Status']),
      referenceCode:
          _readStringNullable(json, 'referenceCode', 'ReferenceCode'),
      actionType: parsePaymentActionType(
          json['actionType'] ?? json['ActionType']),
      actionPayload:
          _readStringNullable(json, 'actionPayload', 'ActionPayload'),
      customerSubmittedAtUtc: _readDateNullable(
          json, 'customerSubmittedAtUtc', 'CustomerSubmittedAtUtc'),
      receiptNumber:
          _readStringNullable(json, 'receiptNumber', 'ReceiptNumber'),
      expiresAtUtc: _readDateNullable(json, 'expiresAtUtc', 'ExpiresAtUtc'),
      createdAtUtc: _readDate(json, 'createdAtUtc', 'CreatedAtUtc'),
      completedAtUtc:
          _readDateNullable(json, 'completedAtUtc', 'CompletedAtUtc'),
    );
  }

  Map<String, dynamic> toJson() => {
        'paymentId': paymentId,
        'paymentMethodCode': paymentMethodCode,
        'providerKey': providerKey,
        'amountMinor': amountMinor,
        'currency': currency,
        'status': status.index,
        if (referenceCode != null) 'referenceCode': referenceCode,
        'actionType': actionType.index,
        if (actionPayload != null) 'actionPayload': actionPayload,
        if (customerSubmittedAtUtc != null)
          'customerSubmittedAtUtc':
              customerSubmittedAtUtc!.toUtc().toIso8601String(),
        if (receiptNumber != null) 'receiptNumber': receiptNumber,
        if (expiresAtUtc != null)
          'expiresAtUtc': expiresAtUtc!.toUtc().toIso8601String(),
        'createdAtUtc': createdAtUtc.toUtc().toIso8601String(),
        if (completedAtUtc != null)
          'completedAtUtc': completedAtUtc!.toUtc().toIso8601String(),
      };

  @override
  List<Object?> get props => [
        paymentId,
        paymentMethodCode,
        providerKey,
        amountMinor,
        currency,
        status,
        referenceCode,
        actionType,
        actionPayload,
        customerSubmittedAtUtc,
        receiptNumber,
        expiresAtUtc,
        createdAtUtc,
        completedAtUtc,
      ];
}

class PaymentTransaction extends Equatable {
  const PaymentTransaction({
    required this.id,
    required this.purpose,
    this.sessionId,
    this.userId,
    required this.paymentMethodCode,
    required this.providerKey,
    required this.amountMinor,
    this.currency = 'EGP',
    required this.status,
    required this.idempotencyKey,
    this.referenceCode,
    this.actionType = PaymentActionTypeX.none,
    this.actionPayload,
    this.customerSubmittedAtUtc,
    this.senderIdentifier,
    this.senderReference,
    this.receiptNumber,
    this.confirmedByUserId,
    this.verificationSource = PaymentVerificationSourceX.none,
    this.failureCode,
    this.failureReason,
    this.reviewNotes,
    this.expiresAtUtc,
    required this.createdAtUtc,
    this.completedAtUtc,
  });

  final String id;
  final PaymentPurposeX purpose;
  final String? sessionId;
  final String? userId;
  final String paymentMethodCode;
  final String providerKey;
  final int amountMinor;
  final String currency;
  final PaymentStatusX status;
  final String idempotencyKey;
  final String? referenceCode;
  final PaymentActionTypeX actionType;
  final String? actionPayload;
  final DateTime? customerSubmittedAtUtc;
  final String? senderIdentifier;
  final String? senderReference;
  final String? receiptNumber;
  final String? confirmedByUserId;
  final PaymentVerificationSourceX verificationSource;
  final String? failureCode;
  final String? failureReason;
  final String? reviewNotes;
  final DateTime? expiresAtUtc;
  final DateTime createdAtUtc;
  final DateTime? completedAtUtc;

  SessionPaymentSummary toSessionSummary() => SessionPaymentSummary(
        paymentId: id,
        paymentMethodCode: paymentMethodCode,
        providerKey: providerKey,
        amountMinor: amountMinor,
        currency: currency,
        status: status,
        referenceCode: referenceCode,
        actionType: actionType,
        actionPayload: actionPayload,
        customerSubmittedAtUtc: customerSubmittedAtUtc,
        receiptNumber: receiptNumber,
        expiresAtUtc: expiresAtUtc,
        createdAtUtc: createdAtUtc,
        completedAtUtc: completedAtUtc,
      );

  factory PaymentTransaction.fromJson(Map<String, dynamic> json) {
    return PaymentTransaction(
      id: _readString(json, 'id', 'Id'),
      purpose: parsePaymentPurpose(json['purpose'] ?? json['Purpose']),
      sessionId: _readStringNullable(json, 'sessionId', 'SessionId'),
      userId: _readStringNullable(json, 'userId', 'UserId'),
      paymentMethodCode:
          _readString(json, 'paymentMethodCode', 'PaymentMethodCode'),
      providerKey: _readString(json, 'providerKey', 'ProviderKey'),
      amountMinor: _readInt(json, 'amountMinor', 'AmountMinor'),
      currency: _readString(json, 'currency', 'Currency', 'EGP'),
      status: parsePaymentStatus(json['status'] ?? json['Status']),
      idempotencyKey:
          _readString(json, 'idempotencyKey', 'IdempotencyKey'),
      referenceCode:
          _readStringNullable(json, 'referenceCode', 'ReferenceCode'),
      actionType:
          parsePaymentActionType(json['actionType'] ?? json['ActionType']),
      actionPayload:
          _readStringNullable(json, 'actionPayload', 'ActionPayload'),
      customerSubmittedAtUtc: _readDateNullable(
          json, 'customerSubmittedAtUtc', 'CustomerSubmittedAtUtc'),
      senderIdentifier:
          _readStringNullable(json, 'senderIdentifier', 'SenderIdentifier'),
      senderReference:
          _readStringNullable(json, 'senderReference', 'SenderReference'),
      receiptNumber:
          _readStringNullable(json, 'receiptNumber', 'ReceiptNumber'),
      confirmedByUserId:
          _readStringNullable(json, 'confirmedByUserId', 'ConfirmedByUserId'),
      verificationSource: parsePaymentVerificationSource(
          json['verificationSource'] ?? json['VerificationSource']),
      failureCode: _readStringNullable(json, 'failureCode', 'FailureCode'),
      failureReason:
          _readStringNullable(json, 'failureReason', 'FailureReason'),
      reviewNotes: _readStringNullable(json, 'reviewNotes', 'ReviewNotes'),
      expiresAtUtc: _readDateNullable(json, 'expiresAtUtc', 'ExpiresAtUtc'),
      createdAtUtc: _readDate(json, 'createdAtUtc', 'CreatedAtUtc'),
      completedAtUtc:
          _readDateNullable(json, 'completedAtUtc', 'CompletedAtUtc'),
    );
  }

  @override
  List<Object?> get props => [
        id,
        purpose,
        sessionId,
        userId,
        paymentMethodCode,
        providerKey,
        amountMinor,
        currency,
        status,
        idempotencyKey,
        referenceCode,
        actionType,
        actionPayload,
        customerSubmittedAtUtc,
        senderIdentifier,
        senderReference,
        receiptNumber,
        confirmedByUserId,
        verificationSource,
        failureCode,
        failureReason,
        reviewNotes,
        expiresAtUtc,
        createdAtUtc,
        completedAtUtc,
      ];
}

class PaymentInitiationResponse extends Equatable {
  const PaymentInitiationResponse({
    required this.payment,
    required this.session,
  });

  final PaymentTransaction payment;
  final SessionSummary session;

  factory PaymentInitiationResponse.fromJson(Map<String, dynamic> json) {
    final payJson =
        (json['payment'] ?? json['Payment']) as Map<String, dynamic>? ??
            const {};
    final sessJson =
        (json['session'] ?? json['Session']) as Map<String, dynamic>? ??
            const {};
    return PaymentInitiationResponse(
      payment: PaymentTransaction.fromJson(payJson),
      session: SessionSummary.fromJson(sessJson),
    );
  }

  @override
  List<Object?> get props => [payment, session];
}

class SessionClaimCode extends Equatable {
  const SessionClaimCode({
    required this.sessionId,
    required this.cartId,
    required this.claimCode,
    required this.expiresAtUtc,
  });

  final String sessionId;
  final String cartId;
  final String claimCode;
  final DateTime expiresAtUtc;

  factory SessionClaimCode.fromJson(Map<String, dynamic> json) {
    return SessionClaimCode(
      sessionId: _readString(json, 'sessionId', 'SessionId'),
      cartId: _readString(json, 'cartId', 'CartId'),
      claimCode: _readString(json, 'claimCode', 'ClaimCode'),
      expiresAtUtc: _readDate(json, 'expiresAtUtc', 'ExpiresAtUtc'),
    );
  }

  @override
  List<Object?> get props => [sessionId, cartId, claimCode, expiresAtUtc];
}

class CheckoutSuccessEvent extends Equatable {
  const CheckoutSuccessEvent({
    required this.cartId,
    required this.sessionId,
    required this.totalPaidMinor,
    required this.receiptHash,
    required this.timestamp,
  });

  final String cartId;
  final String sessionId;
  final int totalPaidMinor;
  final String receiptHash;
  final DateTime timestamp;

  factory CheckoutSuccessEvent.fromJson(Map<String, dynamic> json) {
    return CheckoutSuccessEvent(
      cartId: _readString(json, 'cartId', 'CartId'),
      sessionId: _readString(json, 'sessionId', 'SessionId'),
      totalPaidMinor: _readInt(json, 'totalPaidMinor', 'TotalPaidMinor'),
      receiptHash: _readString(json, 'receiptHash', 'ReceiptHash'),
      timestamp: _readDate(json, 'timestamp', 'Timestamp'),
    );
  }

  @override
  List<Object?> get props =>
      [cartId, sessionId, totalPaidMinor, receiptHash, timestamp];
}

class CartRegistrationResponse extends Equatable {
  const CartRegistrationResponse({
    required this.cartId,
    required this.hardwareToken,
    required this.status,
    this.swVersion,
  });

  final String cartId;
  final String hardwareToken;
  final String status;
  final String? swVersion;

  factory CartRegistrationResponse.fromJson(Map<String, dynamic> json) {
    return CartRegistrationResponse(
      cartId: _readString(json, 'cartId', 'CartId'),
      hardwareToken: _readString(json, 'hardwareToken', 'HardwareToken'),
      status: _readString(json, 'status', 'Status'),
      swVersion: _readStringNullable(json, 'swVersion', 'SwVersion'),
    );
  }

  @override
  List<Object?> get props => [cartId, hardwareToken, status, swVersion];
}

class CartTelemetryResponse extends Equatable {
  const CartTelemetryResponse({
    required this.cartId,
    required this.status,
    this.batteryPct,
    required this.nextReportIntervalSeconds,
    required this.acknowledgedAt,
  });

  final String cartId;
  final String status;
  final int? batteryPct;
  final int nextReportIntervalSeconds;
  final DateTime acknowledgedAt;

  factory CartTelemetryResponse.fromJson(Map<String, dynamic> json) {
    return CartTelemetryResponse(
      cartId: _readString(json, 'cartId', 'CartId'),
      status: _readString(json, 'status', 'Status'),
      batteryPct: _readIntNullable(json, 'batteryPct', 'BatteryPct'),
      nextReportIntervalSeconds: _readInt(
        json,
        'nextReportIntervalSeconds',
        'NextReportIntervalSeconds',
        30,
      ),
      acknowledgedAt: _readDate(json, 'acknowledgedAt', 'AcknowledgedAt'),
    );
  }

  @override
  List<Object?> get props =>
      [cartId, status, batteryPct, nextReportIntervalSeconds, acknowledgedAt];
}

class VariantLookup extends Equatable {
  const VariantLookup({
    required this.id,
    required this.productId,
    required this.categoryId,
    required this.productNameAr,
    required this.productNameEn,
    required this.barcode,
    required this.priceMinor,
    required this.weightG,
  });

  final String id;
  final String productId;
  final String categoryId;
  final String productNameAr;
  final String productNameEn;
  final String barcode;
  final int priceMinor;
  final int weightG;

  factory VariantLookup.fromJson(Map<String, dynamic> json) {
    return VariantLookup(
      id: _readString(json, 'id', 'Id'),
      productId: _readString(json, 'productId', 'ProductId'),
      categoryId: _readString(json, 'categoryId', 'CategoryId'),
      productNameAr: _readString(json, 'productNameAr', 'ProductNameAr'),
      productNameEn: _readString(json, 'productNameEn', 'ProductNameEn'),
      barcode: _readString(json, 'barcode', 'Barcode'),
      priceMinor: _readInt(json, 'priceMinor', 'PriceMinor'),
      weightG: _readInt(json, 'weightG', 'WeightG'),
    );
  }

  @override
  List<Object?> get props => [
        id,
        productId,
        categoryId,
        productNameAr,
        productNameEn,
        barcode,
        priceMinor,
        weightG,
      ];
}

// ---------------------------------------------------------------------------
// Legacy / UI Result Models (preserved + enhanced for movement integration)
// ---------------------------------------------------------------------------

class AddItemResult extends Equatable {
  const AddItemResult({
    required this.success,
    required this.message,
    this.isWeightMismatch = false,
    this.expectedWeightG,
    this.measuredWeightG,
    this.session,
    this.itemNameAr,
    this.itemNameEn,
    this.errorCode,
  });

  final bool success;
  final String message;
  final bool isWeightMismatch;
  final int? expectedWeightG;
  final int? measuredWeightG;
  final SessionSummary? session;
  final String? itemNameAr;
  final String? itemNameEn;
  final String? errorCode;

  factory AddItemResult.fromJson(Map<String, dynamic> json) {
    SessionSummary? s;
    final rawSession = json['session'] ?? json['Session'];
    if (rawSession is Map<String, dynamic>) {
      s = SessionSummary.fromJson(rawSession);
    }
    return AddItemResult(
      success: _readBoolNullable(json, 'success', 'Success') ?? false,
      message: _readString(json, 'message', 'Message'),
      isWeightMismatch:
          _readBoolNullable(json, 'isWeightMismatch', 'IsWeightMismatch') ??
              false,
      expectedWeightG:
          _readIntNullable(json, 'expectedWeightG', 'ExpectedWeightG'),
      measuredWeightG:
          _readIntNullable(json, 'measuredWeightG', 'MeasuredWeightG'),
      session: s,
      errorCode: _readStringNullable(json, 'errorCode', 'ErrorCode'),
    );
  }

  @override
  List<Object?> get props => [
        success,
        message,
        isWeightMismatch,
        expectedWeightG,
        measuredWeightG,
        session,
        itemNameAr,
        itemNameEn,
        errorCode,
      ];
}

class CheckoutResult extends Equatable {
  const CheckoutResult({
    required this.sessionId,
    required this.cartId,
    required this.totalPaidMinor,
    required this.receiptHash,
    required this.closedAt,
    this.itemsCount = 0,
    this.paymentMethod = 'card',
  });

  final String sessionId;
  final String cartId;
  final int totalPaidMinor;
  final String receiptHash;
  final DateTime closedAt;
  final int itemsCount;
  final String paymentMethod;

  factory CheckoutResult.fromJson(
    Map<String, dynamic> json, {
    int itemsCount = 0,
    String paymentMethod = 'card',
  }) {
    return CheckoutResult(
      sessionId: _readString(json, 'sessionId', 'SessionId'),
      cartId: _readString(json, 'cartId', 'CartId'),
      totalPaidMinor: _readInt(json, 'totalPaidMinor', 'TotalPaidMinor'),
      receiptHash: _readString(json, 'receiptHash', 'ReceiptHash'),
      closedAt: _readDate(json, 'closedAt', 'ClosedAt'),
      itemsCount: itemsCount,
      paymentMethod: paymentMethod,
    );
  }

  @override
  List<Object?> get props => [
        sessionId,
        cartId,
        totalPaidMinor,
        receiptHash,
        closedAt,
        itemsCount,
        paymentMethod,
      ];
}
