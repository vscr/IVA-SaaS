namespace IVA.HotelManagement.Core.DTOs;

/// <summary>
/// Pasaport görüntüsü/PDF'inden MRZ (Machine Readable Zone) okunarak çıkarılan konaklayan
/// bilgileri. Admin bu bilgileri formda görüp ONAYLADIKTAN sonra kaydeder — OCR sonucu
/// doğrudan KBS'ye gönderilmez. Ham dosya sunucuda saklanmaz (çıkar-ve-sil).
/// </summary>
public class PassportOcrResultDto
{
    public bool Success { get; set; }
    public string? Error { get; set; }

    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? DocumentNumber { get; set; }

    /// <summary>KBS ülke enum token'ı (ör. "GERMANY"); eşleşme bulunamazsa null (admin elle seçer).</summary>
    public string? CountryCode { get; set; }

    /// <summary>Görüntüleme/arama için ülke adı (KbsCountries.Name).</summary>
    public string? CountryName { get; set; }

    /// <summary>MRZ'deki 3 harfli uyruk kodu (ör. "DEU") — eşleşme bulunamazsa admin'e ipucu.</summary>
    public string? NationalityCode { get; set; }

    public DateTime? BirthDate { get; set; }

    /// <summary>Bazı alanlar okunamadıysa admin'i uyarmak için kısa not.</summary>
    public string? Warning { get; set; }
}
