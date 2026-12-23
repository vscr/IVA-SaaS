using System.Text.RegularExpressions;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Misafir telefonu kuralı (rezervasyon sihirbazındaki <c>validatePhone</c> ile aynı).
/// Türkçe sitede yurt içi numara alan koduyla 10 hanedir: cep (5xx), sabit hat (2xx, 3xx, 4xx) ya da 850.
/// "+" veya "00" ile başlayıp 90 dışı ülke kodu taşıyan numara uluslararası kurala (8-15 hane) tabidir.
/// </summary>
public static partial class GuestPhoneRule
{
    public static bool IsValid(string? phone, string lang)
    {
        if (string.IsNullOrWhiteSpace(phone) || !AllowedCharacters().IsMatch(phone)) return false;
        var trimmed = phone.Trim();
        var digits = new string(trimmed.Where(char.IsDigit).ToArray());
        var international = trimmed.StartsWith('+') || digits.StartsWith("00", StringComparison.Ordinal);
        if (digits.StartsWith("00", StringComparison.Ordinal)) digits = digits[2..];
        if (lang != "tr" || international && !digits.StartsWith("90", StringComparison.Ordinal))
            return digits.Length is >= 8 and <= 15;

        if (digits.Length == 12 && digits.StartsWith("90", StringComparison.Ordinal)) digits = digits[2..];
        if (digits.Length == 11 && digits[0] == '0') digits = digits[1..];
        return digits.Length == 10 && (digits[0] is >= '2' and <= '5' || digits.StartsWith("850", StringComparison.Ordinal));
    }

    [GeneratedRegex(@"^\s*\+?[0-9\s\-\(\)]+$")]
    private static partial Regex AllowedCharacters();
}
