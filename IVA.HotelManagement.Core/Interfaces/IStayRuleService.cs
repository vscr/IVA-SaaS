using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Helpers;

namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>Heritage: kalış kuralları — en az/en çok gece (giriş gününe göre), giriş/çıkış kapalı günler ve satışı durdurulan
/// geceler, oda başına.
/// Hesap <c>StayRules</c>; yönetim Fiyatlandırma sayfasından.</summary>
public interface IStayRuleService
{
    /// <summary>Girişi <paramref name="checkIn"/> olan konaklamanın en az gece sayısı (kural yoksa 1).</summary>
    Task<int> MinNightsAsync(int roomId, DateTime checkIn);

    /// <summary>Tüm kalış kuralları (en az gece + giriş/çıkış kapalı gün).</summary>
    Task<StayRuleCheck> CheckAsync(int roomId, DateTime checkIn, DateTime checkOut);

    /// <summary>Odalar için aynı denetim.</summary>
    Task<IReadOnlyDictionary<int, StayRuleCheck>> CheckAsync(IReadOnlyCollection<int> roomIds, DateTime checkIn, DateTime checkOut);

    /// <summary>Panel uyarısı: konaklama kalış kurallarından birine uymuyorsa metin, uyuyorsa null.</summary>
    Task<string?> PanelWarningAsync(int roomId, DateTime checkIn, DateTime checkOut);

    /// <summary>
    /// Seçilen odalarda [start, end] girişlerine en az gece kuralı koyar; yeni kural eskisinin o günlerini devralır
    /// (kesme/bölme). <paramref name="minNights"/> boş/0/1 ise yalnız kaldırır. Geçmiş günlere dokunulmaz.
    /// </summary>
    Task<(bool Success, string? Error, int Changed)> SetMinStayAsync(
        IReadOnlyCollection<int> roomIds, DateTime start, DateTime end, int? minNights);

    /// <summary>
    /// Seçilen odalarda [start, end] günlerini (isteğe bağlı yalnız <paramref name="weekdays"/>) girişe/çıkışa kapatır;
    /// iki kutu da boşsa kapanışı kaldırır. Geçmiş günlere dokunulmaz.
    /// </summary>
    Task<(bool Success, string? Error, int Changed)> SetDayClosuresAsync(IReadOnlyCollection<int> roomIds,
        DateTime start, DateTime end, bool closedToArrival, bool closedToDeparture, IReadOnlyCollection<DayOfWeek> weekdays);

    /// <summary>
    /// Seçilen odalarda [start, end] girişlerine en çok gece kuralı koyar; o günlerin en az gece kuralı korunur.
    /// <paramref name="maxNights"/> boş/0 ise yalnız kaldırır. En az gece en çok geceden büyük kalırsa hiçbir şey yazılmaz.
    /// </summary>
    Task<(bool Success, string? Error, int Changed)> SetMaxStayAsync(
        IReadOnlyCollection<int> roomIds, DateTime start, DateTime end, int? maxNights);

    /// <summary>
    /// Seçilen odalarda [start, end] gecelerinin (isteğe bağlı yalnız <paramref name="weekdays"/>) satışını durdurur ya da
    /// durdurmayı kaldırır; giriş/çıkış kapanışları korunur. Geçmiş günlere dokunulmaz.
    /// </summary>
    Task<(bool Success, string? Error, int Changed)> SetStopSellAsync(IReadOnlyCollection<int> roomIds,
        DateTime start, DateTime end, bool stopSell, IReadOnlyCollection<DayOfWeek> weekdays);

    /// <summary>Fiyatlandırma sayfasındaki liste (bitişi bugünden önce olanlar hariç).</summary>
    Task<List<StayRestrictionListDto>> ListUpcomingAsync();

    Task<int> DeleteManyAsync(IReadOnlyCollection<int> ids);

    /// <summary>Bugünden sonraki giriş/çıkış kapalı günler, ardışık günler birleşik.</summary>
    Task<List<StayDayClosureListDto>> ListUpcomingClosuresAsync();

    Task<int> DeleteClosuresAsync(IReadOnlyCollection<int> ids);
}
