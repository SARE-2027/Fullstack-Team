import '../../features/cart/presentation/cubit/cart_state.dart';
import '../../l10n/app_localizations.dart';
import '../theme/app_typography.dart';
import 'kiosk_formatter.dart';

abstract final class LanguageHelper {
  static const supportedLocales = ['ar', 'en'];

  static const Map<String, String> _easternArabicDigits = {
    '0': '٠',
    '1': '١',
    '2': '٢',
    '3': '٣',
    '4': '٤',
    '5': '٥',
    '6': '٦',
    '7': '٧',
    '8': '٨',
    '9': '٩',
  };

  /// Converts ASCII digits `0-9` into Eastern Arabic numerals `٠-٩` when
  /// [locale] is Arabic.
  static String formatDigits(String input, String locale) {
    if (!locale.toLowerCase().startsWith('ar')) return input;
    return input.replaceAllMapped(
      RegExp(r'[0-9]'),
      (m) => _easternArabicDigits[m.group(0)!] ?? m.group(0)!,
    );
  }

  static String getNativeName(String code) {
    switch (code.toLowerCase()) {
      case 'ar':
        return 'العربية';
      case 'en':
        return 'English';
      default:
        return code.toUpperCase();
    }
  }

  static String getFontFamily(String code) {
    if (code == 'ar') {
      return AppTypography.arabicFontFamily;
    }
    return AppTypography.englishFontFamily;
  }

  /// Extracts a leading SignalR `HubException` or backend `ERROR_CODE:` prefix.
  static ({String? code, String body}) extractErrorCode(String raw) {
    var body = raw.trim();
    const hubMarker = 'HubException:';
    final hubIdx = body.indexOf(hubMarker);
    if (hubIdx >= 0) {
      body = body.substring(hubIdx + hubMarker.length).trim();
    }
    final colonIdx = body.indexOf(':');
    if (colonIdx > 0) {
      final candidate = body.substring(0, colonIdx).trim();
      if (RegExp(r'^[A-Z][A-Z0-9_]{2,63}$').hasMatch(candidate)) {
        return (
          code: candidate,
          body: body.substring(colonIdx + 1).trim(),
        );
      }
    }
    return (code: null, body: body);
  }

  /// Maps all structured backend RFC 7807 `errorCode`s and SignalR
  /// `HubException` codes to localized Arabic/English messages.
  static String? localizeErrorCode(
    String? code,
    String locale, {
    AppLocalizations? l10n,
  }) {
    if (code == null || code.isEmpty) return null;
    final isAr = locale.toLowerCase().startsWith('ar');
    switch (code.toUpperCase()) {
      case 'INVALID_CART_TOKEN':
      case 'CART_NOT_JOINED':
      case 'INVALID_CART_ID':
      case 'CART_ALREADY_JOINED':
        return isAr
            ? 'تعذر مصادقة العربة مع الخادم. يرجى استدعاء موظف المتجر.'
            : 'Cart authentication failed. Please ask store staff for assistance.';
      case 'REGISTRATION_CLOSED':
        return isAr
            ? 'تسجيل العربات الجديدة مغلق حاليًا من لوحة الإدارة.'
            : 'Cart registration is currently closed by store administration.';
      case 'SESSION_NOT_ACCESSIBLE':
      case 'SESSION_VERSION_CHANGED':
        return isAr
            ? 'تم تحديث الجلسة، يرجى إعادة المحاولة.'
            : 'Session state updated concurrently. Please refresh and try again.';
      case 'SEQUENCE_GAP':
      case 'MOVEMENT_ALREADY_RECORDED':
      case 'EVENT_ID_REUSED':
        return isAr
            ? 'تعذر مزامنة ترتيب حركة السلة. جارٍ إعادة المزامنة.'
            : 'Movement sequence out of sync. Please synchronize and retry.';
      case 'PENDING_CHANGES':
        return isAr
            ? 'يرجى حسم المنتجات المعلقة في السلة أولًا قبل المتابعة.'
            : 'Resolve pending basket changes and removal requests before continuing.';
      case 'EXIT_ORDER_REQUIRED':
      case 'PENDING_MOVEMENT_CHANGED':
      case 'INVALID_ITEM_SELECTION':
        return isAr
            ? 'يرجى تأكيد أقدم حركة إخراج معلقة في السلة أولًا.'
            : 'Please confirm the oldest pending exit movement first.';
      case 'BASKET_WEIGHT_MISMATCH':
      case 'MOVEMENT_WEIGHT_MISMATCH':
      case 'WEIGHT_CONTINUITY_MISMATCH':
      case 'EXIT_WEIGHT_MISMATCH':
      case 'MIXED_UNIDENTIFIED_CHANGES':
      case 'WEIGHT_SNAPSHOT_MISSING':
        return l10n?.weightMismatchWarning ??
            (isAr
                ? 'تم رصد اختلاف في وزن السلة. يرجى مراجعة آخر منتج.'
                : 'Basket weight discrepancy detected. Please re-check your last item.');
      case 'STAFF_REVIEW_ACTIVE':
        return isAr
            ? 'السلة قيد مراجعة الموظف حاليًا.'
            : 'Basket is currently under store staff review.';
      case 'PHYSICAL_EXIT_REQUIRED':
        return isAr
            ? 'أخرج المنتج فعليًا من السلة لتأكيد الإزالة.'
            : 'Physically remove the item from the basket to confirm deletion.';
      case 'UNKNOWN_BARCODE':
      case 'ITEM_NOT_IDENTIFIED':
        return isAr
            ? 'لم يتم العثور على منتج مسجل بهذا الباركود.'
            : 'Product barcode not found in catalog.';
      case 'PRODUCT_UNAVAILABLE':
        return isAr
            ? 'هذا المنتج غير متاح للبيع حاليًا.'
            : 'This product is currently unavailable.';
      case 'PAYMENT_ALREADY_PENDING':
        return isAr
            ? 'توجد محاولة دفع قيد الانتظار لهذه الجلسة بالفعل.'
            : 'A pending payment already exists for this session.';
      case 'INSUFFICIENT_WALLET_BALANCE':
        return isAr
            ? 'رصيد المحفظة غير كافٍ لإتمام عملية الدفع.'
            : 'Insufficient wallet balance to complete payment.';
      case 'AUTHENTICATION_REQUIRED':
        return isAr
            ? 'وسيلة الدفع المختارة تتطلب تسجيل دخول العضو.'
            : 'Please sign in with your member card to use this payment method.';
      case 'PAYMENT_METHOD_DISABLED':
        return isAr
            ? 'وسيلة الدفع المختارة غير متاحة حاليًا.'
            : 'Selected payment method is currently disabled.';
      case 'BELOW_MIN_AMOUNT':
        return isAr
            ? 'قيمة الفاتورة أقل من الحد الأدنى المسموح به لوسيلة الدفع.'
            : 'Order total is below the minimum amount for this payment method.';
      case 'ABOVE_MAX_AMOUNT':
        return isAr
            ? 'قيمة الفاتورة تتجاوز الحد الأقصى المسموح به لوسيلة الدفع.'
            : 'Order total exceeds the maximum limit for this payment method.';
      case 'TOTAL_LIMIT_EXCEEDED':
        return isAr
            ? 'تجاوز إجمالي السلة الحد الأقصى المسموح به.'
            : 'Session total exceeds the supported maximum.';
      case 'EMPTY_CART':
        return isAr
            ? 'السلة فارغة. أضف منتجًا واحدًا على الأقل قبل الدفع.'
            : 'Your cart is empty. Please add at least one item before checkout.';
      case 'SESSION_CLOSED':
        return isAr
            ? 'تم إغلاق جلسة التسوق بالفعل.'
            : 'This shopping session is already closed.';
      case 'SESSION_ALREADY_PAID':
        return isAr
            ? 'تم سداد قيمة هذه الجلسة مسبقًا.'
            : 'This session has already been paid.';
      case 'AMOUNT_MISMATCH':
        return isAr
            ? 'حدث اختلاف في قيمة الفاتورة. يرجى إعادة المحاولة.'
            : 'Payment amount mismatch detected. Please refresh and retry.';
      case 'PAYMENT_METHOD_NOT_CONFIGURED':
        return isAr
            ? 'وسيلة الدفع المختارة غير مفعلة حاليًا.'
            : 'The selected payment method is not configured.';
      case 'PAYMENT_METHOD_UNAVAILABLE':
        return isAr
            ? 'وسيلة الدفع المختارة غير متاحة في الوقت الحالي.'
            : 'The selected payment method is currently unavailable.';
      case 'AUDIT_ACTIVE':
        return isAr
            ? 'السلة قيد الجرد والمراجعة حاليًا من قِبل الموظف.'
            : 'A basket audit is currently in progress.';
      case 'VALIDATION_FAILED':
        return isAr
            ? 'بيانات الطلب غير مكتملة أو غير صالحة.'
            : 'Validation failed. Please check the entered details.';
      case 'UNAUTHORIZED':
      case 'FORBIDDEN':
        return isAr
            ? 'غير مصرح بالعملية. يرجى الاستعانة بموظف المتجر.'
            : 'Unauthorized operation. Please ask store staff for assistance.';
      case 'NOT_FOUND':
        return isAr
            ? 'العنصر المطلوب غير موجود.'
            : 'Requested resource was not found.';
      case 'CONFLICT':
      case 'BUSINESS_RULE_VIOLATION':
        return isAr
            ? 'تعارض في حالة السلة الحالية. يرجى تحديث الشاشة والمحاولة مجددًا.'
            : 'Conflict with current basket state. Please refresh and retry.';
      default:
        return null;
    }
  }

  /// Localizes a weight mismatch or cart error banner into the active [locale]
  /// so shoppers never see raw English backend/engine strings when browsing in Arabic.
  static String localizeBannerMismatch({
    required CartState cartState,
    required AppLocalizations l10n,
    required String locale,
  }) {
    final isAr = locale.toLowerCase().startsWith('ar');
    if (cartState.lastExpectedG != null && cartState.lastMeasuredG != null) {
      if (isAr) {
        final itemName = cartState.lastItemNameAr;
        final expected =
            KioskFormatter.formatNumber(cartState.lastExpectedG, 'ar');
        final measured =
            KioskFormatter.formatNumber(cartState.lastMeasuredG, 'ar');
        if (itemName != null && itemName.isNotEmpty) {
          return 'تنبيه اختلاف الوزن في «$itemName» — المتوقع $expected جم والمقاس $measured جم. لم تتم الإضافة.';
        }
        return 'تنبيه اختلاف الوزن! المتوقع $expected جم والمقاس $measured جم — لم تتم الإضافة.';
      } else {
        final itemName = cartState.lastItemNameEn;
        if (itemName != null && itemName.isNotEmpty) {
          return 'Weight mismatch on "$itemName" — expected ${cartState.lastExpectedG}g, measured ${cartState.lastMeasuredG}g.';
        }
        return 'Weight mismatch! Expected ${cartState.lastExpectedG}g, measured ${cartState.lastMeasuredG}g.';
      }
    }

    return localizeError(
      cartState.bannerMessage,
      l10n,
      locale,
      fallback: l10n.weightMismatchWarning,
    );
  }

  /// Translates any raw backend (.NET RFC 7807 / SignalR HubException) or local
  /// engine error message into natural Arabic or English according to [locale],
  /// formatting digits to Eastern Arabic numerals when [locale] is Arabic.
  static String localizeError(
    String? raw,
    AppLocalizations l10n,
    String locale, {
    String? fallback,
  }) {
    final defaultMsg = fallback ?? l10n.networkError;
    if (raw == null || raw.trim().isEmpty) return formatDigits(defaultMsg, locale);

    final isAr = locale.toLowerCase().startsWith('ar');
    final extracted = extractErrorCode(raw);
    final mappedByCode =
        localizeErrorCode(extracted.code, locale, l10n: l10n);
    if (mappedByCode != null) {
      // Preserve specific barcode when UNKNOWN_BARCODE provides one
      if (extracted.code == 'UNKNOWN_BARCODE') {
        final match =
            RegExp(r'["\x27]([^"\x27]+)["\x27]').firstMatch(extracted.body);
        final barcode = match?.group(1);
        if (barcode != null && barcode.isNotEmpty) {
          final msg = isAr
              ? 'لم يتم العثور على منتج مسجل بالباركود «$barcode». تأكد من الرقم وحاول مجددًا.'
              : 'No product found matching barcode "$barcode". Please verify the code and try again.';
          return formatDigits(msg, locale);
        }
      }
      return formatDigits(mappedByCode, locale);
    }

    final trimmed = extracted.body;
    final lower = trimmed.toLowerCase();

    // 1. Unknown barcode / product not found
    if (lower.contains('no active product') ||
        lower.contains('matching barcode') ||
        (lower.contains('barcode') && lower.contains('not found')) ||
        (lower.contains('variant') && lower.contains('not found'))) {
      final match = RegExp(r'["\x27]([^"\x27]+)["\x27]').firstMatch(trimmed);
      final code = match?.group(1);
      if (isAr) {
        if (code != null && code.isNotEmpty) {
          return formatDigits(
            'لم يتم العثور على منتج مسجل بالباركود «$code». تأكد من الرقم وحاول مجددًا.',
            locale,
          );
        }
        return 'لم يتم العثور على منتج مسجل بهذا الباركود. تأكد من الرقم وحاول مجددًا.';
      } else {
        if (code != null && code.isNotEmpty) {
          return 'No product found matching barcode "$code". Please verify the code and try again.';
        }
        return 'Product barcode not found in catalog. Please verify the code.';
      }
    }

    // 2. Weight discrepancy / mismatch
    if (lower.contains('weight mismatch') ||
        lower.contains('weight discrepancy') ||
        (lower.contains('expected') && lower.contains('measured'))) {
      return l10n.weightMismatchWarning;
    }

    // 3. Session not found / expired
    if (lower.contains('active session not found') ||
        lower.contains('session not found') ||
        lower.contains('no active session')) {
      return isAr
          ? 'الجلسة الحالية غير نشطة. يرجى بدء جلسة تسوق جديدة.'
          : 'Active shopping session not found. Please start a new session.';
    }

    // 4. Item removal error
    if (lower.contains('could not remove item')) {
      return isAr
          ? 'تعذر حذف المنتج من السلة. يرجى المحاولة مرة أخرى.'
          : 'Could not remove item from your basket. Please try again.';
    }

    // 5. Cart offline / invalid cart / battery critical
    if (lower.contains('invalid cart') ||
        lower.contains('cart not found') ||
        lower.contains('disabled') ||
        lower.contains('battery') ||
        lower.contains('maintenance')) {
      return l10n.cartOffline;
    }

    // 6. Session start / close failures
    if (lower.contains('failed to start') || lower.contains('session failed')) {
      return l10n.sessionFailed;
    }
    if (lower.contains('failed to close')) {
      return isAr
          ? 'تعذر إغلاق الجلسة حاليًا. حاول مرة أخرى.'
          : 'Could not close the session. Please try again.';
    }

    // 7. Network / timeout / socket / HTTP client exceptions
    if (lower.contains('timeout') ||
        lower.contains('timed out') ||
        lower.contains('unreachable') ||
        lower.contains('socket') ||
        lower.contains('connection') ||
        lower.contains('network') ||
        lower.contains('clientexception') ||
        lower.contains('empty response') ||
        lower.contains('empty checkout')) {
      return l10n.networkError;
    }

    // 8. Unauthorized / token mismatch
    if (lower.contains('unauthorized') ||
        lower.contains('forbidden') ||
        lower.contains('token')) {
      return isAr
          ? 'غير مصرح بالعملية. يرجى الاستعانة بموظف المتجر.'
          : 'Unauthorized cart operation. Please ask store staff for assistance.';
    }

    // 9. If Arabic is active and the message contains no Arabic script at all,
    // never leak raw English exceptions to the shopper.
    if (isAr && !RegExp(r'[\u0600-\u06FF]').hasMatch(trimmed)) {
      return formatDigits(defaultMsg, locale);
    }

    return formatDigits(trimmed, locale);
  }
}
