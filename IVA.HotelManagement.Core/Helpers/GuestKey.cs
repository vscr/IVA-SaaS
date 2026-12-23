namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// 06.10.2026 (Faz 6.8b): aynı misafiri tanıyan anahtar — "eski misafir" rozeti, misafir profili ve kara liste aynı kuralı
/// kullanır. Telefon (son 10 hane; ülke kodu / baştaki 0 farkı yok sayılır) varsa o, yoksa küçük harf e-posta. İsim tek
/// başına kullanılmaz (yanlış eşleşme). Ayrı bir misafir kaydı yoktur; telefonu farklı yazılan misafir ayrı görünür.
/// </summary>
public static class GuestKey
{
    public const int MaxLength = 160;

    /// <summary>"p:5321234567" ya da "e:ad@ornek.com"; ikisi de boşsa null.</summary>
    public static string? Of(string? phone, string? email)
    {
        var p = NormalizePhone(phone);
        if (p != null) return "p:" + p;
        var e = email?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(e)) return null;
        var key = "e:" + e;
        return key.Length > MaxLength ? key[..MaxLength] : key;
    }

    /// <summary>Son 10 hane (TR numaraları ülke kodundan sonra 10 hane); 10'dan kısaysa tüm rakamlar.</summary>
    public static string? NormalizePhone(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone)) return null;
        var digits = new string(phone.Where(char.IsDigit).ToArray());
        if (digits.Length == 0) return null;
        return digits.Length > 10 ? digits[^10..] : digits;
    }
}
