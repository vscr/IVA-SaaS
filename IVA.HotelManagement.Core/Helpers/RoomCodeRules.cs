namespace IVA.HotelManagement.Core.Helpers;

public static class RoomCodeRules
{
    public const int MaxLength = 10;
    public const string AliasPrefix = "room_code_alias_";
    public static readonly IReadOnlyList<string> Platforms = Array.AsReadOnly(new[] { "booking", "airbnb", "hotels" });

    public static string? Validate(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "Oda kodu zorunludur.";
        if (code.Length > MaxLength) return "Oda kodu en fazla 10 karakter olabilir.";
        if (code.StartsWith("enabled_", StringComparison.OrdinalIgnoreCase))
            return "Oda kodu 'enabled_' ile başlayamaz; bu önek takvim ayarları için ayrılmıştır.";
        if (code.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_'))
            return "Oda kodunda yalnız İngilizce harf, rakam, tire ve alt çizgi kullanılabilir.";
        return null;
    }

    public static string AliasKey(string code) => AliasPrefix + code;
    public static IEnumerable<string> IcalKeys(string code) => Platforms.SelectMany(platform =>
        new[] { $"ical_{platform}_{code}", $"ical_{platform}_enabled_{code}" });
}
