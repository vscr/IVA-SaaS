using System.Globalization;
using System.Text.RegularExpressions;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// ICAO 9303 MRZ (Machine Readable Zone) ayrıştırıcı. Pasaportlar TD3 (2 satır × 44 karakter).
/// OCR çıktısı satır uzunluklarını değiştirebildiği (sondaki &lt; dolguları düşme, satırların
/// bitişik olmaması, araya başka metin girmesi) için sabit konum yerine REGEX ile alanları
/// yakalar — çok daha toleranslı. Çıkan bilgi admin tarafından formda kontrol edilir; check-digit
/// doğrulaması zorunlu tutulmaz.
/// </summary>
public static class MrzParser
{
    public sealed record MrzResult(
        string? LastName, string? FirstName, string? DocumentNumber,
        string? NationalityCode, DateTime? BirthDate, string? Sex, bool ChecksOk);

    // TD3/TD2 ikinci satır çekirdeği: belge(9) + chk + uyruk(3) + doğum(6) + chk + cinsiyet + geçerlilik(6)
    // Uyruk alanında rakam da kabul edilir (OCR O↔0, I↔1 karıştırır); sonra harfe düzeltilir.
    private static readonly Regex Line2Rx = new(
        @"([A-Z0-9<]{9})[0-9<]([A-Z0-9<]{3})([0-9]{6})[0-9<]([MFX<])([0-9]{6})",
        RegexOptions.Compiled);

    public static MrzResult? Parse(string? ocrText)
    {
        if (string.IsNullOrWhiteSpace(ocrText)) return null;

        var lines = ocrText
            .Replace('«', '<').Replace('‹', '<').Replace('≪', '<')
            .Split('\n', '\r')
            .Select(l => new string(l.ToUpperInvariant().Where(c => !char.IsWhiteSpace(c)).ToArray()))
            .Where(l => l.Length >= 10)
            .ToList();

        // 2. satır: regex ile herhangi bir satırda ara (uzunluk/dolgu/konum fark etmez).
        Match? m2 = null;
        foreach (var l in lines)
        {
            var m = Line2Rx.Match(l);
            if (m.Success) { m2 = m; break; }
        }
        // Yedek: OCR 2. satırı iki parçaya böldüyse tüm satırları birleştirip tekrar dene.
        if (m2 == null)
        {
            var joined = string.Concat(lines);
            var m = Line2Rx.Match(joined);
            if (m.Success) m2 = m;
        }

        // 1. satır: 'P' ile başlayan ve isim ayıracı '<<' içeren satır.
        var l1 = lines.FirstOrDefault(l => l.StartsWith("P") && l.Contains("<<"));

        if (m2 == null && l1 == null) return null;

        string? last = null, first = null;
        if (l1 != null)
        {
            // İsim alanı: P + tip(1) + ülke(3) = ilk 5 karakter sonrası. Kısa/eksikse '<<'
            // konumundan da güvenli çıkarım yapılır.
            var nameField = l1.Length > 5 ? l1[5..] : l1;
            if (!nameField.Contains("<<"))
            {
                var idx = l1.IndexOf("<<", StringComparison.Ordinal);
                // '<<' den geriye doğru soyadın başını bulmak zor; standart konumu (5) kullan.
                nameField = l1.Length > 5 ? l1[5..] : l1;
            }
            (last, first) = ParseNameField(nameField);
        }

        string? doc = null, nat = null, sex = null;
        DateTime? dob = null;
        if (m2 != null)
        {
            doc = m2.Groups[1].Value.Replace("<", "").Trim();
            nat = CleanNationality(m2.Groups[2].Value);
            dob = ParseYyMmDd(m2.Groups[3].Value);
            sex = NormalizeSex(m2.Groups[4].Value);
        }

        if (string.IsNullOrWhiteSpace(last) && string.IsNullOrWhiteSpace(first) && string.IsNullOrWhiteSpace(doc))
            return null;

        return new MrzResult(last, first, doc, nat, dob, sex, false);
    }

    // "SURNAME<<GIVEN<NAMES<<<" → (Surname, Given Names)  (title-case, tek boşluklu)
    private static (string? Last, string? First) ParseNameField(string field)
    {
        var parts = field.Split(new[] { "<<" }, 2, StringSplitOptions.None);
        var last = TidyName(parts.Length > 0 ? parts[0] : "");
        var first = TidyName(parts.Length > 1 ? parts[1] : "");
        return (last, first);
    }

    private static string? TidyName(string raw)
    {
        var spaced = raw.Replace('<', ' ').Trim();
        spaced = string.Join(' ', spaced.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (string.IsNullOrWhiteSpace(spaced)) return null;
        var ti = CultureInfo.GetCultureInfo("en-US").TextInfo;
        return ti.ToTitleCase(spaced.ToLowerInvariant());
    }

    private static DateTime? ParseYyMmDd(string s)
    {
        s = new string(s.Where(char.IsDigit).ToArray());
        if (s.Length != 6) return null;
        if (!int.TryParse(s[..2], out var yy) || !int.TryParse(s.Substring(2, 2), out var mm)
            || !int.TryParse(s.Substring(4, 2), out var dd))
            return null;
        if (mm < 1 || mm > 12 || dd < 1 || dd > 31) return null;

        // Doğum tarihi yüzyıl tahmini: iki haneli yıl bugünden büyükse 1900'lü, değilse 2000'li.
        var pivot = DateTime.Today.Year % 100;
        int year = yy <= pivot ? 2000 + yy : 1900 + yy;
        try { return new DateTime(year, mm, dd); }
        catch { return null; }
    }

    // Uyruk MRZ'de 3 HARF'tir; OCR rakam karıştırırsa (O↔0, I↔1, S↔5, B↔8, Z↔2, G↔6)
    // harfe düzeltip yalnızca harfleri döndürür. Ör. "0MN" → "OMN".
    private static string CleanNationality(string raw)
    {
        var fixToLetters = raw.ToUpperInvariant()
            .Replace('0', 'O').Replace('1', 'I').Replace('2', 'Z')
            .Replace('5', 'S').Replace('6', 'G').Replace('8', 'B');
        return new string(fixToLetters.Where(char.IsLetter).ToArray());
    }

    private static string? NormalizeSex(string s) => s?.Trim() switch
    {
        "M" => "M",
        "F" => "F",
        _ => null
    };
}
