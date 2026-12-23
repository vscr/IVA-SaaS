using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Web.Infrastructure;

/// <summary>
/// Heritage KbsAutoExit + otomatik giriş: rezervasyon "Giriş Yapıldı"/"Çıkış Yapıldı" durumuna geçince konaklayanlar için KBS
/// bildirimi (<see cref="IKbsIntegrationService.AutoNotifyOnStatusAsync"/>) ve başarı mesajına eklenecek not. KBS kapalıysa,
/// servis yoksa ya da hata olursa boş not; durum değişikliği hiçbir zaman KBS yüzünden başarısız sayılmaz.
/// </summary>
public static class KbsAutoNotify
{
    public static async Task<string> AfterStatusChangeAsync(HttpContext? http, int reservationId,
        ReservationStatus? oldStatus, ReservationStatus newStatus)
    {
        if (oldStatus == newStatus) return string.Empty;
        var operation = newStatus switch
        {
            ReservationStatus.CheckedIn => KbsOperation.Entry,
            ReservationStatus.CheckedOut => KbsOperation.Exit,
            _ => (KbsOperation?)null
        };
        if (operation == null || http?.RequestServices?.GetService<IKbsIntegrationService>() is not { } kbs) return string.Empty;
        try
        {
            return Note(await kbs.AutoNotifyOnStatusAsync(reservationId, operation.Value, http.RequestAborted), operation.Value);
        }
        catch (Exception ex)
        {
            http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(KbsAutoNotify))
                .LogError(ex, "Otomatik KBS bildirimi hatası. ReservationId={ReservationId}", reservationId);
            return string.Empty;
        }
    }

    /// <summary>Örn. " 2 kişinin KBS çıkışı yapıldı." — başta boşlukla, mevcut mesajın sonuna eklenir; iş yoksa boş.</summary>
    public static string Note(KbsBulkResult? result, KbsOperation operation)
    {
        if (result == null) return string.Empty;
        var label = operation == KbsOperation.Entry ? "girişi" : "çıkışı";
        var parts = new List<string>();
        if (result.Succeeded > 0)
            parts.Add($"{result.Succeeded} kişinin KBS {label} yapıldı.");
        if (result.Failed > 0)
            parts.Add($"{result.Failed} konaklayan için KBS {label} başarısız" +
                      (string.IsNullOrWhiteSpace(result.FirstError) ? "." : $": {result.FirstError}"));
        return parts.Count > 0 ? " " + string.Join(" ", parts) : string.Empty;
    }
}
