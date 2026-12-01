import 'package:equatable/equatable.dart';

import '../../../session/data/models/session_models.dart';

enum WeightBannerKind {
  none,
  verifying,
  success,
  mismatch,
  removed,
  restored,
  removalRequested,
  staffNotified,
}

class CartState extends Equatable {
  const CartState({
    this.isAdding = false,
    this.bannerKind = WeightBannerKind.none,
    this.bannerMessage,
    this.lastExpectedG,
    this.lastMeasuredG,
    this.lastItemNameAr,
    this.lastItemNameEn,
    this.lastRemovedItem,
    this.pendingQueueLength = 0,
    this.paymentMethods = const [],
    this.isLoadingPaymentMethods = false,
    this.activePaymentTx,
    this.paymentError,
  });

  final bool isAdding;
  final WeightBannerKind bannerKind;
  final String? bannerMessage;
  final int? lastExpectedG;
  final int? lastMeasuredG;
  final String? lastItemNameAr;
  final String? lastItemNameEn;

  /// The most recently removed item (offline Undo) or item flagged for
  /// physical removal (online `CancelItemRemoval`).
  final SessionItem? lastRemovedItem;
  final int pendingQueueLength;

  final List<PaymentMethodInfo> paymentMethods;
  final bool isLoadingPaymentMethods;
  final PaymentTransaction? activePaymentTx;
  final String? paymentError;

  CartState copyWith({
    bool? isAdding,
    WeightBannerKind? bannerKind,
    String? bannerMessage,
    int? lastExpectedG,
    int? lastMeasuredG,
    String? lastItemNameAr,
    String? lastItemNameEn,
    SessionItem? lastRemovedItem,
    int? pendingQueueLength,
    List<PaymentMethodInfo>? paymentMethods,
    bool? isLoadingPaymentMethods,
    PaymentTransaction? activePaymentTx,
    String? paymentError,
    bool clearBanner = false,
    bool clearRemovedItem = false,
    bool clearActivePaymentTx = false,
    bool clearPaymentError = false,
  }) {
    return CartState(
      isAdding: isAdding ?? this.isAdding,
      bannerKind:
          clearBanner ? WeightBannerKind.none : (bannerKind ?? this.bannerKind),
      bannerMessage: clearBanner ? null : (bannerMessage ?? this.bannerMessage),
      lastExpectedG:
          clearBanner ? null : (lastExpectedG ?? this.lastExpectedG),
      lastMeasuredG:
          clearBanner ? null : (lastMeasuredG ?? this.lastMeasuredG),
      lastItemNameAr:
          clearBanner ? null : (lastItemNameAr ?? this.lastItemNameAr),
      lastItemNameEn:
          clearBanner ? null : (lastItemNameEn ?? this.lastItemNameEn),
      lastRemovedItem:
          clearRemovedItem ? null : (lastRemovedItem ?? this.lastRemovedItem),
      pendingQueueLength: pendingQueueLength ?? this.pendingQueueLength,
      paymentMethods: paymentMethods ?? this.paymentMethods,
      isLoadingPaymentMethods:
          isLoadingPaymentMethods ?? this.isLoadingPaymentMethods,
      activePaymentTx: clearActivePaymentTx
          ? null
          : (activePaymentTx ?? this.activePaymentTx),
      paymentError:
          clearPaymentError ? null : (paymentError ?? this.paymentError),
    );
  }

  @override
  List<Object?> get props => [
        isAdding,
        bannerKind,
        bannerMessage,
        lastExpectedG,
        lastMeasuredG,
        lastItemNameAr,
        lastItemNameEn,
        lastRemovedItem,
        pendingQueueLength,
        paymentMethods,
        isLoadingPaymentMethods,
        activePaymentTx,
        paymentError,
      ];
}
