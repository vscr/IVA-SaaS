using System.Numerics;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>IBAN biçim ve sağlama (mod 97) denetimi. Türkiye IBAN'ı TR + 24 rakamdır (26 karakter).</summary>
public static class IbanRules
{
    /// <summary>Boşlukları atar, büyük harfe çevirir.</summary>
    public static string Normalize(string? value) =>
        new string((value ?? "").Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray()).ToUpperInvariant();

    /// <summary>Hata metni; geçerliyse <c>null</c>.</summary>
    public static string? Validate(string? value)
    {
        var iban = Normalize(value);
        if (iban.Length == 0) return "IBAN zorunludur.";
        if (iban.Length < 15 || iban.Length > 34 || !iban.All(char.IsAsciiLetterOrDigit)
            || !char.IsAsciiLetter(iban[0]) || !char.IsAsciiLetter(iban[1]) || !char.IsAsciiDigit(iban[2]) || !char.IsAsciiDigit(iban[3]))
            return "IBAN biçimi geçersiz.";
        if (iban.StartsWith("TR", StringComparison.Ordinal) && (iban.Length != 26 || !iban[2..].All(char.IsAsciiDigit)))
            return "Türkiye IBAN'ı TR ile başlayıp 24 rakamla devam etmelidir.";

        var rearranged = iban[4..] + iban[..4];
        var digits = string.Concat(rearranged.Select(c => char.IsAsciiDigit(c) ? c.ToString() : (c - 'A' + 10).ToString()));
        return BigInteger.Parse(digits) % 97 == 1 ? null : "IBAN sağlama hanesi tutmuyor; lütfen kontrol edin.";
    }

    /// <summary>Okunur biçim: dörderli gruplar.</summary>
    public static string Format(string? value)
    {
        var iban = Normalize(value);
        return string.Join(" ", Enumerable.Range(0, (iban.Length + 3) / 4).Select(i => iban.Substring(i * 4, Math.Min(4, iban.Length - i * 4))));
    }
}
