using Ical.Net;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using IServiceProvider = System.IServiceProvider;

namespace IVA.HotelManagement.Infrastructure.Services;

public partial class ICalSyncService(IServiceProvider serviceProvider, ILogger<ICalSyncService> logger,
    IHttpClientFactory? httpClientFactory = null)
{
    public const string AirbnbImportOwner = "ical:airbnb";
    private readonly IServiceProvider _serviceProvider = serviceProvider;
    private readonly ILogger<ICalSyncService> _logger = logger;

    // A namespace excludes known Channex IDs from this legacy warning; it never grants ownership.
    private static IQueryable<Core.Entities.Reservation> LegacyAirbnbReservations(ApplicationDbContext context) =>
        context.Reservations.Where(r => r.TenantId == context.CurrentTenantId
            && r.ImportOwner == null && r.Source == ReservationSources.Airbnb
            && r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow
            && r.ExternalId != null && !r.ExternalId.StartsWith("channex:")
            && r.CheckOutDate > DateTime.Today);

    public static Task<List<ICalOwnershipReview>> GetOwnershipReviewAsync(ApplicationDbContext context,
        CancellationToken ct = default) => LegacyAirbnbReservations(context).AsNoTracking()
        .OrderBy(r => r.Room.RoomCode).ThenBy(r => r.Id)
        .Select(r => new ICalOwnershipReview(r.Id, r.RoomId, r.Room.RoomCode)).ToListAsync(ct);

    public async Task<ICalSyncResult> SyncNowAsync(CancellationToken ct = default)
    {
        var settingService = _serviceProvider.GetRequiredService<ISiteSettingService>();
        var settings = await settingService.GetAllAsync();

        if (settings.GetValueOrDefault("module_ical_sync_enabled") != "true")
        {
            _logger.LogWarning("Manuel senkronizasyon denendi ama module_ical_sync_enabled=false.");
            throw new InvalidOperationException("iCal modülü kapalı. Paket durumunu Tesis ve Yönetim → Entegrasyonlar ve Paketim ekranında görebilirsiniz.");
        }

        if (settings.GetValueOrDefault("ical_sync_enabled") != "true")
        {
            _logger.LogWarning("Manuel senkronizasyon denendi ama ical_sync_enabled=false.");
            throw new InvalidOperationException("iCal senkronizasyonu pasif. Önce aktif edin.");
        }

        return await SyncAllAsync(ct);
    }

    // ===== ANA SENKRONIZASYON =====
    private async Task<ICalSyncResult> SyncAllAsync(CancellationToken ct)
    {
        var result = new ICalSyncResult();
        var context = _serviceProvider.GetRequiredService<ApplicationDbContext>();
        var settingService = _serviceProvider.GetRequiredService<ISiteSettingService>();
        var notificationService = _serviceProvider.GetRequiredService<IReservationNotificationService>();

        var rooms = await context.Rooms.Where(r => r.IsActive).ToListAsync();
        var settings = await settingService.GetAllAsync();

        using var httpClient = httpClientFactory?.CreateClient("ICalFeeds") ?? new HttpClient();
        httpClient.Timeout = TimeSpan.FromSeconds(30);

        // Tek genel limit (16.11.2026): bütün iCal bağlantıları aynı pencereyi kullanır (IcalSyncWindow).
        var syncMonths = IVA.HotelManagement.Core.Helpers.IcalSyncWindow.FromSettings(settings);

        foreach (var room in rooms)
        {
            ct.ThrowIfCancellationRequested();
            var airbnbUrl = settings.GetValueOrDefault($"ical_airbnb_{room.RoomCode}");
            var airbnbEnabled = IsPlatformEnabled(settings, "airbnb", room.RoomCode);
            if (!string.IsNullOrEmpty(airbnbUrl))
            {
                if (airbnbEnabled)
                {
                    try
                    {
                        var warning = await AtomicAirbnbAsync(context, httpClient, notificationService,
                            room.Id, room.RoomCode, airbnbUrl, syncMonths, ct);
                        if (warning == null) result.CompletedFeeds++;
                        else result.Warnings.Add($"Airbnb - {room.RoomCode}: {warning}");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "Airbnb - {RoomCode} sync hatası", room.RoomCode);
                        result.Warnings.Add($"Airbnb - {room.RoomCode}: senkronizasyon hatası, tamamlanamadı.");
                    }
                }
                else
                {
                    _logger.LogInformation(
                        "Airbnb - {RoomCode}: URL tanımlı ama admin panelden pasif edilmiş, sync atlandı.",
                        room.RoomCode);
                }
            }

            var bookingUrl = settings.GetValueOrDefault($"ical_booking_{room.RoomCode}");
            var bookingEnabled = IsPlatformEnabled(settings, "booking", room.RoomCode);
            if (!string.IsNullOrEmpty(bookingUrl))
            {
                if (bookingEnabled)
                {
                    try
                    {
                        var warning = await AtomicBookingAsync(context, httpClient, notificationService,
                            settings, room.Id, room.RoomCode, room.Name, bookingUrl, syncMonths, ct);
                        if (warning == null) result.CompletedFeeds++;
                        else result.Warnings.Add($"Booking - {room.RoomCode}: {warning}");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "Booking - {RoomCode} sync hatası", room.RoomCode);
                        result.Warnings.Add($"Booking - {room.RoomCode}: senkronizasyon hatası, tamamlanamadı.");
                    }
                }
                else
                {
                    _logger.LogInformation(
                        "Booking - {RoomCode}: URL tanımlı ama admin panelden pasif edilmiş, sync atlandı.",
                        room.RoomCode);
                }
            }

            // ===== HOTELS.COM — ALTYAPI HAZIR, İÇERİK BOŞ (format henüz bilinmiyor) =====
            var hotelsUrl = settings.GetValueOrDefault($"ical_hotels_{room.RoomCode}");
            var hotelsEnabled = IsPlatformEnabled(settings, "hotels", room.RoomCode);
            if (!string.IsNullOrEmpty(hotelsUrl) && hotelsEnabled)
            {
                try
                {
                    await SyncFromHotelsAsync(room.RoomCode, hotelsUrl);
                    result.Warnings.Add($"Hotels.com - {room.RoomCode}: senkronizasyon henüz desteklenmiyor.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Hotels.com - {RoomCode} sync hatası", room.RoomCode);
                }
            }
        }

        _logger.LogInformation("iCal senkronizasyonu tamamlandı: {Time}", DateTime.Now);
        return result;
    }

    // ===== ODA + PLATFORM BAZLI AKTİF/PASİF KONTROLÜ =====
    // Admin panelinde (/Admin/Calendar/IcalSettings) her oda için Booking/Airbnb/Hotels
    // ayrı ayrı açılıp kapatılabiliyor ("ical_{platform}_enabled_{RoomCode}" site setting'i).
    // Bu ayar hiç değiştirilmemişse (toggle hiç dokunulmamışsa) varsayılan olarak
    // AKTİF kabul edilir — mevcut/eski odalarda URL zaten girilmiş olabilir, bunların
    // aniden senkron dışı kalmaması için.
    private static bool IsPlatformEnabled(Dictionary<string, string?> settings, string platform, string roomCode)
    {
        var stored = settings.GetValueOrDefault($"ical_{platform}_enabled_{roomCode}");
        return stored != null ? stored == "true" : true;
    }

    // ===== HOTELS.COM SENKRONIZASYON — ALTYAPI HAZIR, İÇERİK BOŞ =====
    // Hotels.com'un iCal export/feed formatı ve URL yapısı elimizde/bilinmiyor
    // (Booking ve Airbnb'nin aksine küçük bağımsız oteller için genelde doğrudan
    // bir iCal linki sağlamıyorlar, Expedia Partner Central üzerinden farklı bir
    // entegrasyon gerekebilir). Bu yüzden bu metod BİLEREK boş bırakıldı:
    // - Hiçbir HTTP isteği ATMIYOR
    // - Hiçbir Reservation/BlockedDate değişikliği YAPMIYOR
    // - Sadece log basıp çıkıyor
    // Admin panelden bir oda için Hotels.com URL'si girilip "aktif" yapılsa bile
    // şu an gerçek bir senkronizasyon gerçekleşmez. Format netleştiğinde bu metod
    // Desteklenen feed'lerle aynı doğrulama ve kilit deseniyle doldurulmalı.
    private Task SyncFromHotelsAsync(string roomCode, string url)
    {
        _logger.LogInformation(
            "Hotels.com - {RoomCode}: URL tanımlı ve aktif ama senkronizasyon mantığı henüz " +
            "uygulanmadı (feed formatı bilinmiyor). Altyapı hazır — Hotels.com'un gerçek iCal/feed " +
            "formatı netleşince burası Airbnb/Booking'dekine benzer şekilde doldurulacak. URL: {Url}",
            roomCode, url);

        return Task.CompletedTask;
    }

    private static bool HasEventUids(string content)
    {
        var unfolded = System.Text.RegularExpressions.Regex.Replace(content, @"\r?\n[ \t]", "");
        var depth = 0;
        var hasUid = false;
        foreach (var line in unfolded.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                if (depth != 0) return false;
                depth = 1;
                hasUid = false;
            }
            else if (depth > 0 && line.StartsWith("BEGIN:", StringComparison.OrdinalIgnoreCase)) depth++;
            else if (depth > 0 && line.StartsWith("END:", StringComparison.OrdinalIgnoreCase))
            {
                if (--depth == 0 && (!hasUid || !line.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase)))
                    return false;
            }
            else if (depth == 1)
            {
                var colon = line.IndexOf(':');
                if (colon < 0 || !line[..colon].Split(';')[0].Equals("UID", StringComparison.OrdinalIgnoreCase)) continue;
                if (hasUid || string.IsNullOrWhiteSpace(line[(colon + 1)..]) || line[(colon + 1)..].Length > 500)
                    return false;
                hasUid = true;
            }
        }
        return depth == 0;
    }

}
