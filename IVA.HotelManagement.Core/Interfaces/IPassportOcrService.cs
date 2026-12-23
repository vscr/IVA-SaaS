using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>
/// Heritage: pasaport görüntüsü/PDF'inden MRZ okuyup konaklayan bilgilerini çıkarır (Google Cloud Vision). Ham dosya saklanmaz;
/// yalnız çıkarılan alanlar döner ve yetkili onayıyla kaydedilir. SaaS: Vision anahtarını platform yöneticisi otel bazında girer
/// (docs/PASSPORT_OCR_VISION.md); otelin anahtarı yoksa platformun servis hesabı (yapılandırma) yedektir. Otel ayarı değildir.
/// </summary>
public interface IPassportOcrService
{
    /// <summary>Geçerli otel için kullanılabilir bir Vision kimliği (otelin anahtarı ya da platform hesabı) varsa true.</summary>
    Task<bool> IsConfiguredAsync(CancellationToken cancellationToken = default);

    Task<PassportOcrResultDto> ExtractAsync(byte[] fileBytes, string contentType, CancellationToken cancellationToken = default);

    /// <summary>Türk kimlik kartı fotoğrafından 11 haneli T.C. kimlik no'yu okur (kontrol haneli).</summary>
    Task<(bool Ok, string? TcNumber, string? Error)> ExtractTcNumberAsync(byte[] fileBytes, string contentType, CancellationToken cancellationToken = default);
}
