using IVA.HotelManagement.Core.Interfaces;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Heritage: rezervasyondaki kimlik/pasaport numarası (<c>Reservation.PassportNumber</c>) veritabanında şifreli durur — KBS
/// konaklayan belgeleriyle aynı altyapı (<see cref="ISensitiveDataProtector"/>; SaaS'ta otel bazlı DataProtection), ayrı amaçla.
/// <list type="bullet">
/// <item>Yazma katıdır: otel bağlamı/koruyucu yoksa numara <b>kaydedilmez</b> (düz metin asla yazılmaz).</item>
/// <item>Okuma fail-soft'tur: çözülemeyen değer gösterilmez (null). Eski düz metin kayıt (önek yok) aynen döner; açılıştaki
/// otel işi (<c>LegacyPassportEncryption</c>) bunları şifreler.</item>
/// </list>
/// </summary>
public static class PassportProtection
{
    public const string Purpose = "reservation:passport:v1";
    /// <summary><c>SensitiveDataProtector</c> çıktısının öneki.</summary>
    public const string EncryptedPrefix = "enc:v1:";

    public static bool IsEncrypted(string? stored) =>
        stored != null && stored.StartsWith(EncryptedPrefix, StringComparison.Ordinal);

    /// <summary>Kaydedilecek değer: boşsa null; şifreleme mümkün değilse null (kaydedilmez).</summary>
    public static string? Protect(ISensitiveDataProtector? protector, string? plaintext)
    {
        var value = plaintext?.Trim();
        if (string.IsNullOrEmpty(value)) return null;
        if (protector is not { IsConfigured: true }) return null;
        return protector.Protect(Purpose, value);
    }

    /// <summary>Ekranda gösterilecek değer. Çözülemezse null.</summary>
    public static string? Reveal(ISensitiveDataProtector? protector, string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return null;
        if (!IsEncrypted(stored)) return stored;   // şifreleme öncesi kayıt (açılışta dönüştürülür)
        if (protector is not { IsConfigured: true }) return null;
        try { return protector.Unprotect(Purpose, stored); }
        catch (InvalidOperationException) { return null; }
    }
}
