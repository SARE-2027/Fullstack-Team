import 'package:intl/intl.dart';

/// Minor-unit helpers. Backend stores monetary values as integer minors (EGP × 100).
abstract final class Money {
  static double toMajor(int minor) => minor / 100.0;

  static String formatMinor(int minor, String localeCode, {String symbol = ''}) {
    final loc = localeCode == 'ar' ? 'ar_EG' : 'en_US';
    final major = toMajor(minor);
    return NumberFormat.currency(locale: loc, symbol: symbol, decimalDigits: 2).format(major);
  }

  /// Splits a minor amount into the raw localized amount string and the
  /// currency marker, so [KioskPriceText] can render the premium
  /// large-number + small-raised-symbol composition.
  static ({String amount, String symbol}) formatMinorSplit(
    int minor,
    String localeCode, {
    required String symbol,
  }) {
    final amount = formatMinor(minor, localeCode, symbol: '').trim();
    return (amount: amount, symbol: symbol);
  }

  /// 14% VAT included model using exact integer basis-point arithmetic
  /// (zero floating-point rounding drift).
  ///
  /// For the standard 14% (`vatBps = 1400`) rate:
  /// `subtotal = (totalMinor * 100 + 57) ~/ 114`, `vat = totalMinor - subtotal`.
  static ({int subtotalMinor, int vatMinor}) splitVat(
    int totalMinor, {
    int vatBps = 1400,
  }) {
    if (totalMinor <= 0) {
      return (subtotalMinor: 0, vatMinor: 0);
    }
    if (vatBps <= 0) {
      return (subtotalMinor: totalMinor, vatMinor: 0);
    }
    if (vatBps == 1400) {
      final subtotal = (totalMinor * 100 + 57) ~/ 114;
      return (subtotalMinor: subtotal, vatMinor: totalMinor - subtotal);
    }
    final denom = 10000 + vatBps;
    final subtotal = (totalMinor * 10000 + (denom ~/ 2)) ~/ denom;
    return (subtotalMinor: subtotal, vatMinor: totalMinor - subtotal);
  }
}
