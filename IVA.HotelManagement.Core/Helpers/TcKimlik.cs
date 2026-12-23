using System.Text.RegularExpressions;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// T.C. Kimlik Numarası doğrulama (checksum) ve OCR metninden çıkarma.
/// KBS Türk kimlikli girişte yalnızca 11 haneli TC no gerekir (ad/soyad/doğum MERNIS'ten gelir),
/// bu yüzden kimlik kartından tek ihtiyaç TC numarasıdır.
/// </summary>
public static class TcKimlik
{
    /// <summary>
    /// TC kimlik no algoritması: 11 hane, ilk hane 0 değil,
    /// 10. hane = ((tek hanelerin toplamı)*7 - (çift hanelerin toplamı)) mod 10,
    /// 11. hane = (ilk 10 hanenin toplamı) mod 10.
    /// </summary>
    public static bool IsValid(string? value) => GuestIdentity.IsValidTc(value);

    /// <summary>OCR metnindeki tüm 11 haneli dizileri deneyip checksum'ı geçen ilk TC no'yu döndürür.</summary>
    public static string? TryExtract(string? ocrText)
    {
        if (string.IsNullOrWhiteSpace(ocrText)) return null;

        // Rakam dışı ayıraçları (boşluk, nokta) temizleyip 11+ haneli blokları da yakalamak için
        // hem ham metinde hem sıkıştırılmış metinde ara.
        foreach (var source in new[] { ocrText, Regex.Replace(ocrText, @"[^0-9]", "") })
        {
            foreach (Match m in Regex.Matches(source, @"\d{11}"))
            {
                // 11 haneli her pencereyi dene (üst üste binen diziler için m.Value yeterli ama
                // uzun rakam bloğunda kayan pencere gerekebilir).
                var block = m.Value;
                for (int i = 0; i + 11 <= block.Length; i++)
                {
                    var candidate = block.Substring(i, 11);
                    if (IsValid(candidate)) return candidate;
                }
            }
            // Uzun bitişik rakam bloklarında kayan pencere (ör. "...123456789010987654321...")
            foreach (Match m in Regex.Matches(source, @"\d{11,}"))
            {
                var block = m.Value;
                for (int i = 0; i + 11 <= block.Length; i++)
                {
                    var candidate = block.Substring(i, 11);
                    if (IsValid(candidate)) return candidate;
                }
            }
        }
        return null;
    }
}
