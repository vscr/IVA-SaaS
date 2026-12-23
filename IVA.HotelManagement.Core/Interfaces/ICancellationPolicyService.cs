using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Core.Interfaces;

// Heritage: sezon bazlı iptal/ön ödeme koşulu. Sistem tazminat HESAPLAMAZ: koşulu çözer, gösterir ve
// rezervasyon anında dondurur; iptalde ne kesileceği otelin kararıdır.
public interface ICancellationPolicyService
{
    // ===== Sezonlar (panel) =====
    Task<List<CancellationPolicyDto>> GetAllAsync();
    Task<CancellationPolicyDto?> GetByIdAsync(int id);
    Task<(bool Success, string? Error)> CreateAsync(CancellationPolicyDto dto);
    Task<(bool Success, string? Error)> UpdateAsync(CancellationPolicyDto dto);
    Task<bool> DeleteAsync(int id);

    // ===== Otel geneli ayarlar (panel) =====
    Task<CancellationPolicyGeneralDto> GetGeneralAsync();
    Task SaveGeneralAsync(CancellationPolicyGeneralDto dto);

    /// <summary>
    /// Bir giriş tarihi + misafir sayısı için geçerli koşulu çözer. roomId ve çıkış tarihi verilirse ön ödeme
    /// tutarı ilk N gecenin gerçek oda fiyatından (o gecelerin çocuk ücreti dahil) hesaplanır.
    /// </summary>
    /// <param name="guestCount">Koşulu SEÇEN kişi sayısı (yetişkin; grupta tüm grubun toplamı).</param>
    /// <param name="pricingGuestCount">Ön ödeme tutarının hesaplandığı yetişkin sayısı (bu odadaki). Boşsa guestCount.</param>
    Task<ResolvedCancellationPolicyDto> ResolveAsync(
        DateTime checkInDate,
        int guestCount,
        DateTime? checkOutDate = null,
        int? roomId = null,
        int? pricingGuestCount = null,
        IReadOnlyList<int>? childAges = null);

    /// <summary>
    /// Tarih seçilmeden önce gösterilen GENEL kural (somut tarih içermez). Bugünden sonra geçerli aktif sezon varsa koşul
    /// tarihe göre değiştiği için "sezona göre değişir" notu; yoksa otelin varsayılan koşulu "girişten N gün öncesine kadar"
    /// biçiminde. Tarih seçilince geçerli koşul <see cref="ResolveAsync"/> ile (rezervasyonla aynı hesap) gösterilir.
    /// </summary>
    Task<string> BuildGeneralSummaryAsync();

    /// <summary>Misafire gösterilecek ve rezervasyona dondurulacak metin (satır satır, "\n").</summary>
    string BuildSummaryText(ResolvedCancellationPolicyDto policy);

    /// <summary>Fiyat planı seçiliyse: iade edilmezde plan koşulu (ücretsiz iptal yok, ön ödeme tamamı), diğerlerinde
    /// plan satırı + sezon koşulu. Plan yoksa tek parametreli sürümle aynı.</summary>
    string BuildSummaryText(ResolvedCancellationPolicyDto policy, ActiveRatePlan? plan);
}
