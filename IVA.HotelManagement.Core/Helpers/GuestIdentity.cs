namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Heritage: misafirin kimlik numarası. T.C. vatandaşından 11 haneli T.C. kimlik no (kontrol haneleriyle), diğerlerinden
/// pasaport no. Numara <c>Reservation.PassportNumber</c>'da otel bazlı şifreli (<see cref="PassportProtection"/>), türü
/// <c>Reservation.IdentityDocumentType</c>'ta. Zorunluluk panel ayarıdır (<see cref="RequiredKey"/>, varsayılan isteğe bağlı);
/// numara şifrelenemiyorsa (otel bağlamı yok) zorunlu sayılmaz.
/// </summary>
public static class GuestIdentity
{
    public const string RequiredKey = "reservation_identity_required";
    public const string TurkishIdentity = "TurkishIdentity";
    public const string Passport = "Passport";
    public const int PassportMinLength = 5;
    public const int MaxLength = 30;

    public static bool IsRequiredSetting(IReadOnlyDictionary<string, string?> settings) =>
        string.Equals(settings.GetValueOrDefault(RequiredKey), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>Misafir formunda zorunlu mu: ayar açık ve numara şifrelenebiliyor.</summary>
    public static bool IsRequired(IReadOnlyDictionary<string, string?> settings, bool canEncrypt) =>
        canEncrypt && IsRequiredSetting(settings);

    /// <summary>Panel etiketi.</summary>
    public static string Label(IVA.HotelManagement.Core.Enums.GuestDocumentType? type) => type switch
    {
        IVA.HotelManagement.Core.Enums.GuestDocumentType.TurkishIdentity => "T.C. Kimlik No",
        IVA.HotelManagement.Core.Enums.GuestDocumentType.Passport => "Pasaport No",
        IVA.HotelManagement.Core.Enums.GuestDocumentType.ForeignIdentity => "Yabancı Kimlik No",
        _ => "Kimlik / Pasaport No"
    };

    /// <summary>Formdan gelen tür: yalnız T.C. kimlik ve pasaport; tanınmayan değer null.</summary>
    public static string? ParseType(string? value) => value?.Trim() switch
    {
        TurkishIdentity or "tc" => TurkishIdentity,
        Passport or "passport" => Passport,
        _ => null
    };

    /// <summary>Pasaport: harf ve rakam (boşluk ve tire yok sayılır), 5–30 karakter. Büyük harfe çevrilmiş halini döndürür.</summary>
    public static string? NormalizePassport(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var s = new string(value.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray()).ToUpperInvariant();
        return s.Length is >= PassportMinLength and <= MaxLength && s.All(char.IsAsciiLetterOrDigit) ? s : null;
    }

    /// <summary>T.C. kimlik no: boşluklar atılır, 11 hane ve kontrol haneleri tutmalı.</summary>
    public static string? NormalizeTc(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var s = new string(value.Where(c => !char.IsWhiteSpace(c)).ToArray());
        return IsValidTc(s) ? s : null;
    }

    /// <summary>Türü bilinmeyen numara (eski form): geçerli T.C. kimlik no ise o, değilse pasaport.</summary>
    public static string Infer(string number) => IsValidTc(number.Trim()) ? TurkishIdentity : Passport;

    /// <summary>
    /// 11 hane, ilk hane 0 değil; 10. hane = ((tek hanelerin toplamı)*7 - (çift hanelerin toplamı)) mod 10,
    /// 11. hane = (ilk 10 hanenin toplamı) mod 10.
    /// </summary>
    public static bool IsValidTc(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var s = value.Trim();
        if (s.Length != 11 || !s.All(char.IsAsciiDigit)) return false;

        var d = s.Select(c => c - '0').ToArray();
        if (d[0] == 0) return false;

        var digit10 = ((d[0] + d[2] + d[4] + d[6] + d[8]) * 7 - (d[1] + d[3] + d[5] + d[7])) % 10;
        if (digit10 < 0) digit10 += 10;
        return digit10 == d[9] && d.Take(10).Sum() % 10 == d[10];
    }
}
