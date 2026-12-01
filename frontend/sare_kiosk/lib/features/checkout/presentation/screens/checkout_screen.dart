import 'package:flutter/material.dart';
import 'package:flutter_bloc/flutter_bloc.dart';
import 'package:go_router/go_router.dart';
import 'package:qr_flutter/qr_flutter.dart';

import '../../../../core/config/kiosk_config_exports.dart';
import '../../../../core/routing/app_router.dart';
import '../../../../core/theme/app_colors.dart';
import '../../../../core/theme/app_typography.dart';
import '../../../../core/utils/kiosk_formatter.dart';
import '../../../../core/utils/language_helper.dart';
import '../../../../core/utils/money.dart';
import '../../../../core/widgets/kiosk_widgets.dart';
import '../../../../l10n/app_localizations.dart';
import '../../../cart/data/repositories/cart_repository.dart';
import '../../../cart/data/repositories/local_smart_cart_engine.dart';
import '../../../cart/presentation/cubit/cart_cubit.dart';
import '../../../cart/presentation/cubit/cart_state.dart';
import '../../../session/data/models/session_models.dart';
import '../../../session/presentation/cubit/session_cubit.dart';
import '../../../session/presentation/cubit/session_state.dart';

class CheckoutScreen extends StatefulWidget {
  const CheckoutScreen({
    super.key,
    required this.sessionId,
    required this.onToggleLocale,
    required this.onToggleTheme,
    required this.isDarkMode,
  });

  final String sessionId;
  final VoidCallback onToggleLocale;
  final VoidCallback onToggleTheme;
  final bool isDarkMode;

  @override
  State<CheckoutScreen> createState() => _CheckoutScreenState();
}

class _CheckoutScreenState extends State<CheckoutScreen> {
  String _selectedMethod = 'card';
  bool _navigatedOut = false;

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addPostFrameCallback((_) async {
      if (!mounted) return;
      final sessionCubit = context.read<SessionCubit>();
      if (widget.sessionId.isNotEmpty) {
        final cur = sessionCubit.state.session?.sessionId;
        if (cur != widget.sessionId) {
          await sessionCubit.hydrate(widget.sessionId);
        }
      }
      if (!mounted) return;
      await context.read<CartCubit>().loadPaymentMethods();
    });
  }

  void _handleSessionListener(BuildContext context, SessionState state) {
    if (_navigatedOut) return;
    final checkout = state.checkout;
    final session = state.session;

    if (checkout != null) {
      _navigatedOut = true;
      context.go(
        AppRoutes.receipt,
        extra: {
          'receiptHash': checkout.receiptHash,
          'totalMinor': checkout.totalPaidMinor,
          'sessionId': checkout.sessionId,
          'itemsCount': checkout.itemsCount,
          'paymentMethod': checkout.paymentMethod,
        },
      );
      return;
    }

    if (session != null && !session.isOpen) {
      _navigatedOut = true;
      if (session.isPaid) {
        final pay = session.lastPayment;
        context.go(
          AppRoutes.receipt,
          extra: {
            'receiptHash':
                pay?.receiptNumber ?? pay?.referenceCode ?? session.sessionId,
            'totalMinor': pay?.amountMinor ?? session.totalMinor,
            'sessionId': session.sessionId,
            'itemsCount': session.itemsCount,
            'paymentMethod': pay?.paymentMethodCode ?? _selectedMethod,
          },
        );
      } else {
        context.read<SessionCubit>().reset();
        context.go(AppRoutes.welcome);
      }
    }
  }

  Future<void> _confirm(SessionSummary session) async {
    final cartCubit = context.read<CartCubit>();
    if (session.isOfflineMode) {
      final ok = await cartCubit.checkout(paymentMethod: _selectedMethod);
      if (!ok || !mounted) return;
      final checkout = context.read<SessionCubit>().state.checkout;
      if (checkout != null && !_navigatedOut) {
        _navigatedOut = true;
        context.go(
          AppRoutes.receipt,
          extra: {
            'receiptHash': checkout.receiptHash,
            'totalMinor': checkout.totalPaidMinor,
            'sessionId': checkout.sessionId,
            'itemsCount': checkout.itemsCount,
            'paymentMethod': checkout.paymentMethod,
          },
        );
      }
      return;
    }

    await cartCubit.initiatePayment(_selectedMethod);
  }

  Future<void> _showClaimCodeDialog() async {
    final code = await context.read<SessionCubit>().createClaimCode();
    if (!mounted || code == null) return;

    final l10n = AppLocalizations.of(context)!;
    final colors = context.colors;

    await showDialog<void>(
      context: context,
      barrierColor: colors.scrim,
      builder: (dialogContext) => Dialog(
        backgroundColor: Theme.of(dialogContext).colorScheme.surface,
        shape: RoundedRectangleBorder(
          borderRadius: BorderRadius.circular(24),
          side: BorderSide(color: colors.borderStrong, width: 1.4),
        ),
        child: ConstrainedBox(
          constraints: const BoxConstraints(maxWidth: 420),
          child: Padding(
            padding: const EdgeInsets.all(24),
            child: Column(
              mainAxisSize: MainAxisSize.min,
              children: [
                CustomText(
                  l10n.claimOnMobileTitle,
                  fontSize: 18,
                  fontWeight: FontWeight.w800,
                  textAlign: TextAlign.center,
                ),
                const SizedBox(height: 6),
                CustomText(
                  l10n.claimOnMobileSubtitle,
                  fontSize: 12.5,
                  color: colors.textSecondary,
                  textAlign: TextAlign.center,
                ),
                const SizedBox(height: 16),
                Container(
                  padding: const EdgeInsets.all(12),
                  decoration: BoxDecoration(
                    color: Colors.white,
                    borderRadius: BorderRadius.circular(16),
                  ),
                  child: QrImageView(
                    data: 'SARE_CLAIM:${code.sessionId}:${code.claimCode}',
                    version: QrVersions.auto,
                    size: 164,
                    backgroundColor: Colors.white,
                  ),
                ),
                const SizedBox(height: 14),
                Container(
                  padding: const EdgeInsets.symmetric(
                    horizontal: 16,
                    vertical: 10,
                  ),
                  decoration: BoxDecoration(
                    color: colors.surfaceAlt,
                    borderRadius: BorderRadius.circular(12),
                    border: Border.all(color: colors.border),
                  ),
                  child: CustomText(
                    code.claimCode,
                    fontSize: 18,
                    fontWeight: FontWeight.w800,
                    color: colors.brand,
                    tabularFigures: true,
                  ),
                ),
                const SizedBox(height: 18),
                KioskButton(
                  text: l10n.ok,
                  onPressed: () => Navigator.of(dialogContext).pop(),
                ),
              ],
            ),
          ),
        ),
      ),
    );
  }

  Future<void> _showAttachNfcDialog() async {
    final l10n = AppLocalizations.of(context)!;
    final colors = context.colors;
    final ctrl = TextEditingController();

    final uid = await showDialog<String>(
      context: context,
      barrierColor: colors.scrim,
      builder: (dialogContext) => Dialog(
        backgroundColor: Theme.of(dialogContext).colorScheme.surface,
        shape: RoundedRectangleBorder(
          borderRadius: BorderRadius.circular(24),
          side: BorderSide(color: colors.borderStrong, width: 1.4),
        ),
        child: ConstrainedBox(
          constraints: const BoxConstraints(maxWidth: 440),
          child: Padding(
            padding: const EdgeInsets.all(24),
            child: Column(
              mainAxisSize: MainAxisSize.min,
              crossAxisAlignment: CrossAxisAlignment.stretch,
              children: [
                CustomText(
                  l10n.attachMemberButton,
                  fontSize: 18,
                  fontWeight: FontWeight.w800,
                ),
                const SizedBox(height: 6),
                CustomText(
                  l10n.nfcModalSubtitle,
                  fontSize: 12.5,
                  color: colors.textSecondary,
                ),
                const SizedBox(height: 14),
                KioskTextField(
                  controller: ctrl,
                  hintText: l10n.nfcInputHint,
                  prefixIcon: Icon(
                    Icons.nfc_rounded,
                    color: colors.textSecondary,
                  ),
                ),
                const SizedBox(height: 16),
                Row(
                  children: [
                    Expanded(
                      child: KioskButton(
                        text: l10n.cancel,
                        variant: KioskButtonVariant.secondary,
                        onPressed: () => Navigator.of(dialogContext).pop(),
                      ),
                    ),
                    const SizedBox(width: 10),
                    Expanded(
                      child: KioskButton(
                        text: l10n.confirm,
                        onPressed: () =>
                            Navigator.of(dialogContext).pop(ctrl.text.trim()),
                      ),
                    ),
                  ],
                ),
              ],
            ),
          ),
        ),
      ),
    );
    ctrl.dispose();

    if (!mounted || uid == null || uid.isEmpty) return;
    final ok = await context.read<SessionCubit>().attachCustomer(uid);
    if (ok && mounted) {
      await context.read<CartCubit>().loadPaymentMethods();
    }
  }

  Future<void> _showTransferProofDialog(String paymentId) async {
    final l10n = AppLocalizations.of(context)!;
    final colors = context.colors;
    final senderCtrl = TextEditingController();
    final refCtrl = TextEditingController();

    final submitted = await showDialog<bool>(
      context: context,
      barrierColor: colors.scrim,
      builder: (dialogContext) => Dialog(
        backgroundColor: Theme.of(dialogContext).colorScheme.surface,
        shape: RoundedRectangleBorder(
          borderRadius: BorderRadius.circular(24),
          side: BorderSide(color: colors.borderStrong, width: 1.4),
        ),
        child: ConstrainedBox(
          constraints: const BoxConstraints(maxWidth: 460),
          child: Padding(
            padding: const EdgeInsets.all(24),
            child: Column(
              mainAxisSize: MainAxisSize.min,
              crossAxisAlignment: CrossAxisAlignment.stretch,
              children: [
                CustomText(
                  l10n.submitTransferProof,
                  fontSize: 18,
                  fontWeight: FontWeight.w800,
                ),
                const SizedBox(height: 14),
                KioskTextField(
                  controller: senderCtrl,
                  hintText: l10n.senderIdentifierLabel,
                ),
                const SizedBox(height: 10),
                KioskTextField(
                  controller: refCtrl,
                  hintText: l10n.senderReferenceLabel,
                ),
                const SizedBox(height: 16),
                Row(
                  children: [
                    Expanded(
                      child: KioskButton(
                        text: l10n.cancel,
                        variant: KioskButtonVariant.secondary,
                        onPressed: () =>
                            Navigator.of(dialogContext).pop(false),
                      ),
                    ),
                    const SizedBox(width: 10),
                    Expanded(
                      child: KioskButton(
                        text: l10n.confirm,
                        onPressed: () =>
                            Navigator.of(dialogContext).pop(true),
                      ),
                    ),
                  ],
                ),
              ],
            ),
          ),
        ),
      ),
    );

    final sender = senderCtrl.text.trim();
    final ref = refCtrl.text.trim();
    senderCtrl.dispose();
    refCtrl.dispose();

    if (submitted != true || !mounted) return;
    await context.read<CartCubit>().submitTransferProof(
          paymentId: paymentId,
          senderIdentifier: sender.isEmpty ? null : sender,
          senderReference: ref.isEmpty ? null : ref,
        );
  }

  IconData _iconForMethod(PaymentMethodInfo m) {
    switch (m.iconKey?.toLowerCase() ?? m.code.toLowerCase()) {
      case 'wallet':
      case 'instapay':
      case 'vodafone_cash':
      case 'mock_qr':
        return Icons.qr_code_2_rounded;
      case 'cashier':
      case 'cash':
        return Icons.storefront_rounded;
      case 'card':
      case 'pos':
      default:
        return Icons.contactless_rounded;
    }
  }

  String _instructionForMethod(
    PaymentMethodInfo method,
    AppLocalizations l10n,
    String locale,
    String cartNumber,
  ) {
    final desc = method.displayDescription(locale);
    if (desc != null && desc.trim().isNotEmpty) return desc;
    switch (method.code) {
      case 'wallet':
        return l10n.paymentMethodInstructionWallet;
      case 'cashier':
      case 'cash':
        return l10n.paymentMethodInstructionCashier(cartNumber);
      case 'card':
      case 'pos':
      default:
        return l10n.paymentMethodInstructionCard;
    }
  }

  @override
  Widget build(BuildContext context) {
    final l10n = AppLocalizations.of(context)!;
    final locale = Localizations.localeOf(context).languageCode;
    final config = context.kioskConfig;

    return BlocListener<SessionCubit, SessionState>(
      listener: _handleSessionListener,
      child: BlocBuilder<SessionCubit, SessionState>(
        builder: (context, sessionState) {
          return BlocBuilder<CartCubit, CartState>(
            builder: (context, cartState) {
              final session = sessionState.session;
              final colors = context.colors;

              if (session == null) {
                if (sessionState.isLoading) {
                  return KioskScaffold(
                    onToggleLocale: widget.onToggleLocale,
                    onToggleTheme: widget.onToggleTheme,
                    isDarkMode: widget.isDarkMode,
                    body: const KioskCartShimmerSkeleton(),
                  );
                }
                final errMsg = LanguageHelper.localizeError(
                  sessionState.error,
                  l10n,
                  locale,
                  fallback: l10n.checkoutLoadError,
                );
                return KioskScaffold(
                  onToggleLocale: widget.onToggleLocale,
                  onToggleTheme: widget.onToggleTheme,
                  isDarkMode: widget.isDarkMode,
                  body: Center(
                    child: ConstrainedBox(
                      constraints: const BoxConstraints(maxWidth: 460),
                      child: Padding(
                        padding: const EdgeInsets.all(24),
                        child: KioskSurfaceCard(
                          padding: const EdgeInsets.all(24),
                          borderRadius: 20,
                          child: Column(
                            mainAxisSize: MainAxisSize.min,
                            children: [
                              Icon(
                                Icons.error_outline_rounded,
                                size: 44,
                                color: colors.danger,
                              ),
                              const SizedBox(height: 12),
                              CustomText(
                                l10n.checkoutLoadError,
                                fontSize: 17,
                                fontWeight: FontWeight.w800,
                                textAlign: TextAlign.center,
                              ),
                              const SizedBox(height: 6),
                              CustomText(
                                errMsg,
                                fontSize: 13,
                                color: colors.textSecondary,
                                textAlign: TextAlign.center,
                              ),
                              const SizedBox(height: 18),
                              Row(
                                children: [
                                  Expanded(
                                    child: KioskButton(
                                      text: l10n.retry,
                                      variant: KioskButtonVariant.secondary,
                                      onPressed: () {
                                        if (widget.sessionId.isNotEmpty) {
                                          context
                                              .read<SessionCubit>()
                                              .hydrate(widget.sessionId);
                                        }
                                      },
                                    ),
                                  ),
                                  const SizedBox(width: 10),
                                  Expanded(
                                    child: KioskButton(
                                      text: l10n.backToCart,
                                      onPressed: () {
                                        if (widget.sessionId.isNotEmpty) {
                                          context.go(
                                            '${AppRoutes.cart}?sessionId=${widget.sessionId}',
                                          );
                                        } else {
                                          context.go(AppRoutes.welcome);
                                        }
                                      },
                                    ),
                                  ),
                                ],
                              ),
                            ],
                          ),
                        ),
                      ),
                    ),
                  ),
                );
              }

              final totalMinor = session.totalMinor;
              final split = Money.splitVat(totalMinor);
              final subLabel = Money.formatMinor(
                split.subtotalMinor,
                locale,
                symbol: ' ${l10n.currencySymbol}',
              );
              final vatLabel = Money.formatMinor(
                split.vatMinor,
                locale,
                symbol: ' ${l10n.currencySymbol}',
              );

              Widget? banner;
              if (cartState.bannerKind == WeightBannerKind.mismatch) {
                final msg = LanguageHelper.localizeBannerMismatch(
                  cartState: cartState,
                  l10n: l10n,
                  locale: locale,
                );
                banner = KioskStatusBanner(
                  key: ValueKey('banner-mismatch-$msg'),
                  message: msg,
                  status: KioskBannerStatus.discrepancy,
                );
              } else if (cartState.paymentError != null) {
                final msg = LanguageHelper.localizeError(
                  cartState.paymentError,
                  l10n,
                  locale,
                );
                banner = KioskStatusBanner(
                  key: ValueKey('banner-pay-err-$msg'),
                  message: msg,
                  status: KioskBannerStatus.discrepancy,
                );
              }

              final shopperLabel = session.isMember
                  ? l10n.memberShopperBadge(
                      session.userName ?? session.nfcUid ?? '')
                  : l10n.guestShopperBadge;

              return KioskScaffold(
                onToggleLocale: widget.onToggleLocale,
                onToggleTheme: widget.onToggleTheme,
                isDarkMode: widget.isDarkMode,
                floatingBanner: banner,
                extraStatusBadge: KioskStatusBadge(
                  leading: Icon(
                    session.isMember
                        ? Icons.verified_user_rounded
                        : Icons.person_outline_rounded,
                    size: 16,
                    color: session.isMember
                        ? colors.verified
                        : colors.textSecondary,
                  ),
                  label: shopperLabel,
                ),
                body: LayoutBuilder(
                  builder: (context, constraints) {
                    final isWide = constraints.maxWidth >= 900;
                    return Padding(
                      padding: const EdgeInsets.fromLTRB(24, 10, 24, 18),
                      child: Column(
                        crossAxisAlignment: CrossAxisAlignment.stretch,
                        children: [
                          Row(
                            mainAxisAlignment: MainAxisAlignment.spaceBetween,
                            children: [
                              Column(
                                crossAxisAlignment: CrossAxisAlignment.start,
                                children: [
                                  CustomText(
                                    l10n.checkoutTitle,
                                    fontSize: 22,
                                    fontWeight: FontWeight.w800,
                                    letterSpacing: -0.3,
                                  ),
                                  const SizedBox(height: 2),
                                  Row(
                                    children: [
                                      Icon(
                                        session.canCheckout
                                            ? Icons.verified_rounded
                                            : Icons.warning_amber_rounded,
                                        size: 14,
                                        color: session.canCheckout
                                            ? colors.verified
                                            : colors.warning,
                                      ),
                                      const SizedBox(width: 6),
                                      CustomText(
                                        '${l10n.itemsCount(session.itemsCount)} • ${session.canCheckout ? l10n.weightMatchSuccess : l10n.resolvePendingFirst}',
                                        fontSize: 13,
                                        color: colors.textSecondary,
                                        tabularFigures: true,
                                      ),
                                    ],
                                  ),
                                ],
                              ),
                              KioskPriceText(
                                minor: totalMinor,
                                amountSize: 28,
                                amountColor: colors.brand,
                              ),
                            ],
                          ),
                          const SizedBox(height: 14),
                          Expanded(
                            child: isWide
                                ? Row(
                                    crossAxisAlignment:
                                        CrossAxisAlignment.stretch,
                                    children: [
                                      Expanded(
                                        flex: 5,
                                        child: _buildInvoiceCard(
                                          context,
                                          session: session,
                                          l10n: l10n,
                                          locale: locale,
                                          colors: colors,
                                          subLabel: subLabel,
                                          vatLabel: vatLabel,
                                          totalMinor: totalMinor,
                                        ),
                                      ),
                                      const SizedBox(width: 20),
                                      Expanded(
                                        flex: 6,
                                        child: _buildRightPanel(
                                          context,
                                          session: session,
                                          l10n: l10n,
                                          locale: locale,
                                          colors: colors,
                                          cartNumber: config.cartNumber,
                                          cartState: cartState,
                                        ),
                                      ),
                                    ],
                                  )
                                : SingleChildScrollView(
                                    child: Column(
                                      children: [
                                        _buildInvoiceCard(
                                          context,
                                          session: session,
                                          l10n: l10n,
                                          locale: locale,
                                          colors: colors,
                                          subLabel: subLabel,
                                          vatLabel: vatLabel,
                                          totalMinor: totalMinor,
                                          shrinkWrap: true,
                                        ),
                                        const SizedBox(height: 16),
                                        _buildRightPanel(
                                          context,
                                          session: session,
                                          l10n: l10n,
                                          locale: locale,
                                          colors: colors,
                                          cartNumber: config.cartNumber,
                                          cartState: cartState,
                                        ),
                                      ],
                                    ),
                                  ),
                          ),
                        ],
                      ),
                    );
                  },
                ),
              );
            },
          );
        },
      ),
    );
  }

  Widget _buildRightPanel(
    BuildContext context, {
    required SessionSummary session,
    required AppLocalizations l10n,
    required String locale,
    required AppColorTheme colors,
    required String cartNumber,
    required CartState cartState,
  }) {
    if (!session.canCheckout) {
      return KioskSurfaceCard(
        padding: const EdgeInsets.all(24),
        borderRadius: 20,
        borderColor: colors.warning.withValues(alpha: 0.45),
        child: Column(
          mainAxisSize: MainAxisSize.min,
          children: [
            Icon(Icons.warning_amber_rounded, size: 42, color: colors.warning),
            const SizedBox(height: 12),
            CustomText(
              l10n.resolvePendingFirst,
              fontSize: 16,
              fontWeight: FontWeight.w800,
              textAlign: TextAlign.center,
            ),
            const SizedBox(height: 6),
            if (session.basketState == BasketStateX.needsStaff)
              CustomText(
                l10n.basketNeedsStaffSubtitle,
                fontSize: 13,
                color: colors.textSecondary,
                textAlign: TextAlign.center,
              ),
            const SizedBox(height: 18),
            KioskButton(
              text: l10n.backToCart,
              icon: Icons.arrow_back_rounded,
              onPressed: () {
                if (context.canPop()) {
                  context.pop();
                } else {
                  context.go('${AppRoutes.cart}?sessionId=${widget.sessionId}');
                }
              },
            ),
          ],
        ),
      );
    }

    final activePay = session.activePayment;
    final activeTx = cartState.activePaymentTx;
    if (activePay != null && activePay.isPending) {
      return _buildActivePaymentPanel(
        context,
        session: session,
        payment: activePay,
        tx: activeTx,
        l10n: l10n,
        colors: colors,
        cartState: cartState,
      );
    }

    return _buildPaymentColumn(
      context,
      session: session,
      l10n: l10n,
      locale: locale,
      colors: colors,
      cartNumber: cartNumber,
      cartState: cartState,
    );
  }

  String _formatActionPayload(String payload) {
    final trimmed = payload.trim();
    if (trimmed.toLowerCase().startsWith('tel:')) {
      try {
        return Uri.decodeFull(trimmed.substring(4));
      } catch (_) {
        return trimmed.substring(4);
      }
    }
    return trimmed;
  }

  Widget _buildActivePaymentPanel(
    BuildContext context, {
    required SessionSummary session,
    required SessionPaymentSummary payment,
    required PaymentTransaction? tx,
    required AppLocalizations l10n,
    required AppColorTheme colors,
    required CartState cartState,
  }) {
    final isMockQr = payment.providerKey == 'mock_qr' ||
        payment.paymentMethodCode == 'mock_qr';
    final qrPayload = payment.actionPayload ??
        payment.referenceCode ??
        payment.paymentId;
    final methodInfo = cartState.paymentMethods
        .where((m) => m.code == payment.paymentMethodCode)
        .firstOrNull;
    final supportsTransferProof = (methodInfo?.supportsTransferProof ?? false) ||
        payment.actionType == PaymentActionTypeX.transferInstructions;

    return SingleChildScrollView(
      child: KioskSurfaceCard(
        padding: const EdgeInsets.all(20),
        borderRadius: 20,
        borderColor: colors.brand.withValues(alpha: 0.4),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            CustomText(
              l10n.paymentPendingTitle,
              fontSize: 17,
              fontWeight: FontWeight.w800,
              textAlign: TextAlign.center,
            ),
            const SizedBox(height: 14),
            if (payment.actionType == PaymentActionTypeX.qrUrl) ...[
              Center(
                child: Container(
                  padding: const EdgeInsets.all(12),
                  decoration: BoxDecoration(
                    color: Colors.white,
                    borderRadius: BorderRadius.circular(16),
                  ),
                  child: QrImageView(
                    data: qrPayload,
                    version: QrVersions.auto,
                    size: 168,
                    backgroundColor: Colors.white,
                  ),
                ),
              ),
              const SizedBox(height: 12),
            ],
            if (payment.referenceCode != null &&
                payment.referenceCode!.isNotEmpty) ...[
              Container(
                padding:
                    const EdgeInsets.symmetric(horizontal: 16, vertical: 12),
                decoration: BoxDecoration(
                  color: colors.surfaceAlt,
                  borderRadius: BorderRadius.circular(14),
                  border: Border.all(color: colors.border),
                ),
                child: Row(
                  mainAxisAlignment: MainAxisAlignment.spaceBetween,
                  children: [
                    CustomText(
                      l10n.paymentReferenceCode,
                      fontSize: 13,
                      color: colors.textSecondary,
                      fontWeight: FontWeight.w600,
                    ),
                    CustomText(
                      payment.referenceCode!,
                      fontSize: 16,
                      fontWeight: FontWeight.w800,
                      color: colors.brand,
                      tabularFigures: true,
                    ),
                  ],
                ),
              ),
              const SizedBox(height: 12),
            ],
            if (payment.actionPayload != null &&
                payment.actionPayload!.isNotEmpty &&
                payment.actionType == PaymentActionTypeX.transferInstructions) ...[
              Container(
                padding: const EdgeInsets.all(14),
                decoration: BoxDecoration(
                  color: colors.surfaceAlt,
                  borderRadius: BorderRadius.circular(14),
                  border: Border.all(color: colors.border),
                ),
                child: CustomText(
                  _formatActionPayload(payment.actionPayload!),
                  fontSize: 13,
                ),
              ),
              const SizedBox(height: 12),
            ],
            if (supportsTransferProof) ...[
              KioskButton(
                text: l10n.submitTransferProof,
                icon: Icons.upload_file_rounded,
                isLoading: cartState.isAdding,
                onPressed: cartState.isAdding
                    ? null
                    : () => _showTransferProofDialog(payment.paymentId),
              ),
              const SizedBox(height: 10),
            ],
            if (isMockQr) ...[
              Row(
                children: [
                  Expanded(
                    child: KioskButton(
                      text: l10n.simulateMockSuccess,
                      icon: Icons.check_circle_outline_rounded,
                      onPressed: cartState.isAdding
                          ? null
                          : () => context.read<CartCubit>().simulateMockPayment(
                                paymentId: payment.paymentId,
                                succeed: true,
                              ),
                    ),
                  ),
                  const SizedBox(width: 10),
                  Expanded(
                    child: KioskButton(
                      text: l10n.simulateMockFail,
                      variant: KioskButtonVariant.danger,
                      onPressed: cartState.isAdding
                          ? null
                          : () => context.read<CartCubit>().simulateMockPayment(
                                paymentId: payment.paymentId,
                                succeed: false,
                              ),
                    ),
                  ),
                ],
              ),
              const SizedBox(height: 10),
            ],
            KioskButton(
              text: l10n.cancelPayment,
              variant: KioskButtonVariant.secondary,
              onPressed: cartState.isAdding
                  ? null
                  : () => context
                      .read<CartCubit>()
                      .cancelActivePayment(payment.paymentId),
            ),
          ],
        ),
      ),
    );
  }

  Widget _buildInvoiceCard(
    BuildContext context, {
    required SessionSummary session,
    required AppLocalizations l10n,
    required String locale,
    required AppColorTheme colors,
    required String subLabel,
    required String vatLabel,
    required int totalMinor,
    bool shrinkWrap = false,
  }) {
    final itemsList = ListView.separated(
      shrinkWrap: shrinkWrap,
      physics: shrinkWrap ? const NeverScrollableScrollPhysics() : null,
      itemCount: session.items.length,
      separatorBuilder: (_, _) => Divider(height: 14, color: colors.border),
      itemBuilder: (context, index) {
        final item = session.items[index];
        final catalogProduct = LocalSmartCartEngine.findByBarcode(item.barcode);
        final categoryLabel = catalogProduct != null
            ? (locale == 'ar'
                ? catalogProduct.categoryAr
                : catalogProduct.categoryEn)
            : l10n.toleranceBadge;
        final itemIcon = catalogProduct?.icon ?? Icons.shopping_bag_rounded;
        final price = Money.formatMinor(
          item.lineTotalMinor,
          locale,
          symbol: ' ${l10n.currencySymbol}',
        );
        final unitPrice = Money.formatMinor(
          item.unitPriceMinor,
          locale,
          symbol: ' ${l10n.currencySymbol}',
        );
        final qtyStr = KioskFormatter.formatNumber(item.quantity, locale);
        final subLine = item.quantity > 1
            ? '$categoryLabel • $qtyStr × $unitPrice'
            : categoryLabel;

        return Row(
          children: [
            Container(
              width: 36,
              height: 36,
              decoration: BoxDecoration(
                color: colors.brand.withValues(alpha: 0.10),
                borderRadius: BorderRadius.circular(10),
                border: Border.all(
                  color: colors.brand.withValues(alpha: 0.22),
                ),
              ),
              child: Icon(
                itemIcon,
                size: 18,
                color: colors.brand,
              ),
            ),
            const SizedBox(width: 10),
            Expanded(
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  CustomText(
                    item.displayName(locale),
                    fontSize: 13.5,
                    fontWeight: FontWeight.w700,
                    maxLines: 1,
                  ),
                  const SizedBox(height: 2),
                  CustomText(
                    subLine,
                    fontSize: 11.5,
                    color: colors.textSecondary,
                    maxLines: 1,
                    tabularFigures: true,
                  ),
                ],
              ),
            ),
            const SizedBox(width: 8),
            CustomText(
              price,
              fontSize: 13.5,
              fontWeight: FontWeight.w700,
              tabularFigures: true,
            ),
          ],
        );
      },
    );

    return RepaintBoundary(
      child: KioskSurfaceCard(
        padding: const EdgeInsets.all(18),
        borderRadius: 20,
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          mainAxisSize: shrinkWrap ? MainAxisSize.min : MainAxisSize.max,
          children: [
            KioskSectionLabel(
              l10n.orderItemsHeading,
              accent: colors.brand,
            ),
            const SizedBox(height: 10),
            if (shrinkWrap) itemsList else Expanded(child: itemsList),
            Padding(
              padding: const EdgeInsets.symmetric(vertical: 11),
              child: CustomPaint(
                size: const Size(100, 2),
                painter: _ReceiptPerforationPainter(color: colors.borderStrong),
              ),
            ),
            _kv(l10n.subtotal, subLabel, colors),
            const SizedBox(height: 6),
            _kv(l10n.tax, vatLabel, colors),
            const Padding(
              padding: EdgeInsets.symmetric(vertical: 10),
              child: KioskHairlineDivider(),
            ),
            Row(
              children: [
                Expanded(
                  child: CustomText(
                    l10n.orderTotal,
                    fontSize: 15,
                    fontWeight: FontWeight.w700,
                    maxLines: 1,
                  ),
                ),
                const SizedBox(width: 8),
                KioskPriceText(minor: totalMinor, amountSize: 22),
              ],
            ),
          ],
        ),
      ),
    );
  }

  Widget _buildPaymentColumn(
    BuildContext context, {
    required SessionSummary session,
    required AppLocalizations l10n,
    required String locale,
    required AppColorTheme colors,
    required String cartNumber,
    required CartState cartState,
  }) {
    final methods = cartState.paymentMethods.isNotEmpty
        ? cartState.paymentMethods
        : CartRepository.offlineFallbackMethods.methods;

    final effectiveSelected = methods.any((m) => m.code == _selectedMethod)
        ? _selectedMethod
        : methods
            .firstWhere(
              (m) => m.isEligibleForCurrentContext,
              orElse: () => methods.first,
            )
            .code;
    if (effectiveSelected != _selectedMethod) {
      WidgetsBinding.instance.addPostFrameCallback((_) {
        if (mounted) setState(() => _selectedMethod = effectiveSelected);
      });
    }

    final selectedInfo = methods.firstWhere(
      (m) => m.code == effectiveSelected,
      orElse: () => methods.first,
    );

    return SingleChildScrollView(
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          ...methods.map(
            (m) => Padding(
              padding: const EdgeInsets.only(bottom: 10),
              child: _TenderMethodCard(
                icon: _iconForMethod(m),
                label: m.displayName(locale),
                subtitle: !m.isEligibleForCurrentContext ? m.ineligibleReason : null,
                selected: effectiveSelected == m.code,
                enabled: m.isEligibleForCurrentContext,
                colors: colors,
                onTap: () => setState(() => _selectedMethod = m.code),
              ),
            ),
          ),
          const SizedBox(height: 4),
          AnimatedSwitcher(
            duration: AppTypography.base,
            switchInCurve: AppTypography.enterCurve,
            switchOutCurve: AppTypography.exitCurve,
            transitionBuilder: (child, animation) => FadeTransition(
              opacity: animation,
              child: SlideTransition(
                position: Tween<Offset>(
                  begin: const Offset(0, 0.16),
                  end: Offset.zero,
                ).animate(animation),
                child: child,
              ),
            ),
            child: Container(
              key: ValueKey(effectiveSelected),
              padding: const EdgeInsets.all(14),
              decoration: BoxDecoration(
                gradient: colors.verifiedGradient,
                borderRadius: BorderRadius.circular(14),
                border: Border.all(
                  color: colors.verified.withValues(alpha: 0.34),
                ),
              ),
              child: Row(
                children: [
                  Container(
                    padding: const EdgeInsets.all(7),
                    decoration: BoxDecoration(
                      color: colors.verified.withValues(alpha: 0.16),
                      borderRadius: BorderRadius.circular(9),
                    ),
                    child: Icon(
                      Icons.verified_user_outlined,
                      size: 18,
                      color: colors.verified,
                    ),
                  ),
                  const SizedBox(width: 12),
                  Expanded(
                    child: CustomText(
                      _instructionForMethod(
                        selectedInfo,
                        l10n,
                        locale,
                        cartNumber,
                      ),
                      fontSize: 12.5,
                      color: colors.verified,
                      fontWeight: FontWeight.w600,
                    ),
                  ),
                ],
              ),
            ),
          ),
          if (!session.isOfflineMode) ...[
            const SizedBox(height: 12),
            Row(
              children: [
                Expanded(
                  child: KioskButton(
                    text: l10n.claimOnMobileButton,
                    icon: Icons.qr_code_rounded,
                    variant: KioskButtonVariant.secondary,
                    onPressed: _showClaimCodeDialog,
                  ),
                ),
                if (!session.isMember) ...[
                  const SizedBox(width: 10),
                  Expanded(
                    child: KioskButton(
                      text: l10n.attachMemberButton,
                      icon: Icons.contactless_rounded,
                      variant: KioskButtonVariant.secondary,
                      onPressed: _showAttachNfcDialog,
                    ),
                  ),
                ],
              ],
            ),
          ],
          const SizedBox(height: 18),
          Row(
            children: [
              Expanded(
                child: KioskButton(
                  text: l10n.cancelCheckout,
                  icon: Icons.arrow_back_rounded,
                  variant: KioskButtonVariant.secondary,
                  onPressed: () {
                    if (context.canPop()) {
                      context.pop();
                    } else {
                      context.go(
                        '${AppRoutes.cart}?sessionId=${widget.sessionId}',
                      );
                    }
                  },
                ),
              ),
              const SizedBox(width: 12),
              Expanded(
                flex: 2,
                child: KioskButton(
                  text: l10n.confirm,
                  icon: Icons.check_circle_outline_rounded,
                  isLoading: cartState.isAdding,
                  onPressed: cartState.isAdding ||
                          session.itemsCount == 0 ||
                          !selectedInfo.isEligibleForCurrentContext
                      ? null
                      : () => _confirm(session),
                ),
              ),
            ],
          ),
        ],
      ),
    );
  }

  Widget _kv(String k, String v, AppColorTheme colors) {
    return Row(
      children: [
        Expanded(
          child: CustomText(
            k,
            fontSize: 13,
            color: colors.textSecondary,
            maxLines: 1,
          ),
        ),
        const SizedBox(width: 8),
        CustomText(
          v,
          fontSize: 13,
          fontWeight: FontWeight.w600,
          color: colors.textSecondary,
          tabularFigures: true,
          maxLines: 1,
        ),
      ],
    );
  }
}

class _TenderMethodCard extends StatefulWidget {
  const _TenderMethodCard({
    required this.icon,
    required this.label,
    this.subtitle,
    required this.selected,
    this.enabled = true,
    required this.colors,
    required this.onTap,
  });

  final IconData icon;
  final String label;
  final String? subtitle;
  final bool selected;
  final bool enabled;
  final AppColorTheme colors;
  final VoidCallback onTap;

  @override
  State<_TenderMethodCard> createState() => _TenderMethodCardState();
}

class _TenderMethodCardState extends State<_TenderMethodCard> {
  bool _pressed = false;

  @override
  Widget build(BuildContext context) {
    final primary = Theme.of(context).colorScheme.primary;
    final colors = widget.colors;

    return Opacity(
      opacity: widget.enabled ? 1.0 : 0.55,
      child: Listener(
        onPointerDown: (_) {
          if (widget.enabled) setState(() => _pressed = true);
        },
        onPointerUp: (_) {
          if (_pressed) setState(() => _pressed = false);
        },
        onPointerCancel: (_) {
          if (_pressed) setState(() => _pressed = false);
        },
        child: AnimatedScale(
          scale: _pressed ? 0.982 : 1.0,
          duration: _pressed ? AppTypography.fast : AppTypography.base,
          curve: _pressed ? Curves.easeOut : AppTypography.springCurve,
          child: Material(
            color: Colors.transparent,
            child: InkWell(
              onTap: widget.enabled ? widget.onTap : null,
              borderRadius: BorderRadius.circular(16),
              child: KioskSurfaceCard(
                padding:
                    const EdgeInsets.symmetric(horizontal: 16, vertical: 14),
                borderRadius: 16,
                borderColor: widget.selected ? colors.brand : null,
                borderWidth: widget.selected ? 1.8 : 1.2,
                glow: widget.selected ? colors.brandGlow : null,
                child: Row(
                  children: [
                    AnimatedContainer(
                      duration: AppTypography.base,
                      curve: AppTypography.enterCurve,
                      padding: const EdgeInsets.all(10),
                      decoration: BoxDecoration(
                        gradient: widget.selected ? colors.brandGradient : null,
                        color: widget.selected ? null : colors.surfaceAlt,
                        borderRadius: BorderRadius.circular(12),
                        border: widget.selected
                            ? Border.all(
                                color: Colors.white.withValues(alpha: 0.22),
                              )
                            : Border.all(color: colors.border),
                      ),
                      child: Icon(
                        widget.icon,
                        size: 20,
                        color: widget.selected
                            ? colors.onBrand
                            : colors.textSecondary,
                      ),
                    ),
                    const SizedBox(width: 14),
                    Expanded(
                      child: Column(
                        crossAxisAlignment: CrossAxisAlignment.start,
                        children: [
                          CustomText(
                            widget.label,
                            fontSize: 14.5,
                            fontWeight: FontWeight.w700,
                          ),
                          if (widget.subtitle != null &&
                              widget.subtitle!.isNotEmpty) ...[
                            const SizedBox(height: 2),
                            CustomText(
                              widget.subtitle!,
                              fontSize: 11.5,
                              color: colors.danger,
                            ),
                          ],
                        ],
                      ),
                    ),
                    AnimatedScale(
                      scale: widget.selected ? 1.0 : 0.86,
                      duration: AppTypography.base,
                      curve: AppTypography.springCurve,
                      child: Icon(
                        widget.selected
                            ? Icons.check_circle_rounded
                            : Icons.circle_outlined,
                        size: 22,
                        color: widget.selected ? primary : colors.textFaint,
                      ),
                    ),
                  ],
                ),
              ),
            ),
          ),
        ),
      ),
    );
  }
}

class _ReceiptPerforationPainter extends CustomPainter {
  _ReceiptPerforationPainter({required this.color});

  final Color color;

  @override
  void paint(Canvas canvas, Size size) {
    final paint = Paint()
      ..color = color.withValues(alpha: 0.55)
      ..strokeWidth = 1.2
      ..strokeCap = StrokeCap.round;

    const dashWidth = 5.0;
    const dashSpace = 5.0;
    double x = 0;
    final y = size.height / 2;
    while (x < size.width) {
      canvas.drawLine(
        Offset(x, y),
        Offset((x + dashWidth).clamp(0.0, size.width), y),
        paint,
      );
      x += dashWidth + dashSpace;
    }
  }

  @override
  bool shouldRepaint(covariant _ReceiptPerforationPainter oldDelegate) =>
      color != oldDelegate.color;
}
