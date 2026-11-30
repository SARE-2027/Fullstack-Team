using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SARE.Application.Common.Interfaces.Payments;

namespace SARE.Infrastructure.Payments;

/// <summary>
/// Parses Arabic and English Vodafone Cash SMS messages and InstaPay transfer notifications.
/// Strictly ignores outgoing/debit notifications to prevent false payment confirmations.
/// </summary>
public sealed partial class TransferNotificationParser : ITransferNotificationParser
{
    public ParsedTransferNotification Parse(string providerKey, string rawMessage)
    {
        var normalizedProvider = providerKey.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(rawMessage))
            return new(false, normalizedProvider, null, null, null, "Empty message.");

        var normalizedText = NormalizeDigits(rawMessage);

        var hasIncoming = IncomingIndicatorRegex().IsMatch(normalizedText);
        var hasOutgoing = OutgoingIndicatorRegex().IsMatch(normalizedText);
        if (!hasIncoming || (hasOutgoing && !StrictIncomingOverrideRegex().IsMatch(normalizedText)))
        {
            return new(false, normalizedProvider, null, null, null,
                "Message does not appear to be an incoming credit/received transfer notification.");
        }

        var amountMinor = ExtractAmountMinor(normalizedText);
        if (!amountMinor.HasValue || amountMinor.Value <= 0)
        {
            return new(false, normalizedProvider, null, null, null, "Could not parse transfer amount.");
        }

        var referenceMatch = ReferenceCodeRegex().Match(normalizedText);
        var referenceCode = referenceMatch.Success ? referenceMatch.Value.ToUpperInvariant() : null;

        var sender = ExtractSender(normalizedProvider, normalizedText);
        return new(true, normalizedProvider, amountMinor, sender, referenceCode);
    }

    private static int? ExtractAmountMinor(string text)
    {
        foreach (var regex in AmountPatterns())
        {
            var match = regex.Match(text);
            if (!match.Success) continue;

            var rawNumber = match.Groups["amount"].Value.Replace(",", string.Empty);
            if (decimal.TryParse(rawNumber, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var major)
                && major > 0 && major <= 500_000m)
            {
                return (int)decimal.Round(major * 100m, 0, MidpointRounding.AwayFromZero);
            }
        }

        return null;
    }

    private static string? ExtractSender(string providerKey, string text)
    {
        if (providerKey == "instapay")
        {
            var ipa = IpaRegex().Match(text);
            if (ipa.Success) return ipa.Value.ToLowerInvariant();
        }

        var senderPhone = SenderPhoneContextRegex().Match(text);
        if (senderPhone.Success) return NormalizeEgyptPhone(senderPhone.Groups["phone"].Value);

        var anyPhone = EgyptPhoneRegex().Match(text);
        if (anyPhone.Success) return NormalizeEgyptPhone(anyPhone.Value);

        var ipaFallback = IpaRegex().Match(text);
        if (ipaFallback.Success) return ipaFallback.Value.ToLowerInvariant();

        return null;
    }

    private static string NormalizeEgyptPhone(string raw)
    {
        var digits = new string(raw.Where(char.IsDigit).ToArray());
        if (digits.StartsWith("201") && digits.Length == 12) return "0" + digits[2..];
        return digits;
    }

    private static string NormalizeDigits(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            sb.Append(ch switch
            {
                >= '\u0660' and <= '\u0669' => (char)('0' + (ch - '\u0660')),
                >= '\u06F0' and <= '\u06F9' => (char)('0' + (ch - '\u06F0')),
                '\u066B' => '.', // Arabic decimal separator
                '\u066C' => ',', // Arabic thousands separator
                _ => ch
            });
        }

        return sb.ToString();
    }

    private static IEnumerable<Regex> AmountPatterns()
    {
        yield return AmountAfterKeywordArabicRegex();
        yield return AmountBeforeCurrencyRegex();
        yield return AmountAfterCurrencyRegex();
    }

    [GeneratedRegex(@"(?:تم\s*استلام|استلمت|تم\s*ايداع|تم\s*إيداع|تم\s*اضافة|تم\s*إضافة|وصلتك|حوالة\s*واردة|received|credited|deposited|incoming\s+transfer)", RegexOptions.IgnoreCase)]
    private static partial Regex IncomingIndicatorRegex();

    [GeneratedRegex(@"(?:تم\s*تحويل\s*مبلغ.*(?:إلى|الى|لرقم)|you\s+(?:sent|transferred)\s+.*to\s+|تم\s*خصم|debited|paid\s+to)", RegexOptions.IgnoreCase)]
    private static partial Regex OutgoingIndicatorRegex();

    [GeneratedRegex(@"(?:تم\s*استلام|استلمت|you\s+received|received\s+(?:egp|le|\d))", RegexOptions.IgnoreCase)]
    private static partial Regex StrictIncomingOverrideRegex();

    [GeneratedRegex(@"\bSARE-[A-Z0-9]{6}\b", RegexOptions.IgnoreCase)]
    private static partial Regex ReferenceCodeRegex();

    [GeneratedRegex(@"(?:مبلغ|قيمة|بقيمة)\s*(?<amount>\d{1,3}(?:,\d{3})*(?:\.\d{1,2})?|\d+(?:\.\d{1,2})?)", RegexOptions.IgnoreCase)]
    private static partial Regex AmountAfterKeywordArabicRegex();

    [GeneratedRegex(@"(?<amount>\d{1,3}(?:,\d{3})*(?:\.\d{1,2})?|\d+(?:\.\d{1,2})?)\s*(?:جنيه|ج\.م|جم|ج\b|EGP|LE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex AmountBeforeCurrencyRegex();

    [GeneratedRegex(@"\b(?:EGP|LE)\s*(?<amount>\d{1,3}(?:,\d{3})*(?:\.\d{1,2})?|\d+(?:\.\d{1,2})?)", RegexOptions.IgnoreCase)]
    private static partial Regex AmountAfterCurrencyRegex();

    [GeneratedRegex(@"(?:من\s*رقم|من\s*محفظة|من|from)\s*[:\-]?\s*(?<phone>(?:\+?20|0)1[0125]\d{8})\b", RegexOptions.IgnoreCase)]
    private static partial Regex SenderPhoneContextRegex();

    [GeneratedRegex(@"(?<!\d)(?:\+?20|0)1[0125]\d{8}(?!\d)")]
    private static partial Regex EgyptPhoneRegex();

    [GeneratedRegex(@"\b[a-zA-Z0-9._\-]+@instapay\b", RegexOptions.IgnoreCase)]
    private static partial Regex IpaRegex();
}
