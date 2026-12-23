using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Models;

namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>Heritage: konaklayanların KBS giriş/çıkış/güncelleme bildirimi ve günlüğü.</summary>
public interface IKbsIntegrationService
{
    Task<KbsServiceResult> SendEntryAsync(int reservationGuestId, CancellationToken cancellationToken = default);
    Task<KbsServiceResult> SendExitAsync(int reservationGuestId, CancellationToken cancellationToken = default);
    /// <summary>Hatalı girilen konaklayan bilgisini KBS'te düzeltir (yalnız girişi yapılmışsa).</summary>
    Task<KbsServiceResult> SendUpdateAsync(int reservationGuestId, CancellationToken cancellationToken = default);

    /// <summary>Rezervasyondaki tüm konaklayanlar — zaten bildirilen ya da uygun olmayan atlanır.</summary>
    Task<KbsBulkResult> SendBulkAsync(int reservationId, KbsOperation operation, CancellationToken cancellationToken = default);

    /// <summary>
    /// Rezervasyon "Giriş Yapıldı"/"Çıkış Yapıldı" olunca: çıkışta KBS açıksa girişi yapılmış herkes için çıkış; girişte
    /// yalnız otomatik bildirim de açıksa giriş. KBS kapalı/eksikse hiç deneme yapılmaz ve null döner.
    /// </summary>
    Task<KbsBulkResult?> AutoNotifyOnStatusAsync(int reservationId, KbsOperation operation, CancellationToken cancellationToken = default);
}
