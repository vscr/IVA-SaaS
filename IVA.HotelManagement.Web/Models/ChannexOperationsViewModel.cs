using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Services.Channels;

namespace IVA.HotelManagement.Web.Models;

public sealed class ChannexOperationsViewModel
{
    public bool SupportAvailable { get; set; }
    public bool SupportRequestedRecently { get; set; }
    public bool ConnectionProblem { get; set; }
    public List<ChannelOwnerBooking> RecentBookings { get; set; } = [];
    public List<string> ConnectedSites { get; set; } = [];
    public List<ChannelOwnerIssue> OwnerIssues { get; set; } = [];
    public string OwnerTone => !Configured && !ConnectionProblem ? "neutral"
        : ConnectionProblem || Outage != null || FeedStale ? "danger"
        : !PlatformActive || FailedJobCount > 0 || OwnerIssues.Count > 0 || !VerifyDone ? "warning" : "success";
    public string OwnerSummary => OwnerTone switch
    {
        "danger" => "Bağlantıda sorun var. " + (SupportRequestedRecently ? "Destek ekibimiz bakıyor." : "Destek isteyin."),
        "warning" => OwnerIssues.Count > 0 ? "Dikkat gerekiyor: rezervasyonları kontrol edin."
            : "Dikkat gerekiyor: bağlantınız destek ekibi tarafından kontrol edilmeli.",
        "success" => "Kanallarınız güncel.",
        _ => "Kanal bağlantısı henüz kurulmadı."
    };
    public bool Configured { get; set; }
    public string PropertyId { get; set; } = "";
    public ChannexEnvironment Environment { get; set; } = ChannexEnvironment.Staging;
    // Connection step (step 1 of the single-page wizard):
    public string TimeZoneId { get; set; } = "Europe/Istanbul";
    public int HorizonDays { get; set; } = 90;
    public bool HasSavedApiKey { get; set; }
    // Read-only reflection of the single platform activation. The tenant cannot toggle it here.
    public bool PlatformActive { get; set; }
    public string PlatformStatusText { get; set; } = "Platform aktivasyonu bekleniyor";
    public string? PlatformStatusDetail { get; set; }
    public ChannexOutage? Outage { get; set; }
    public bool SavedInDatabase { get; set; }
    public string? Error { get; set; }
    public string? Message { get; set; }
    public string? Warning { get; set; }
    public ChannexSyncState? State { get; set; }
    public ChannexReadbackDetails? ReadbackDetails { get; set; }
    public List<ChannelSyncOutbox> Jobs { get; set; } = [];
    public List<ChannelBookingRevision> Revisions { get; set; } = [];
    public List<ChannelSyncIssue> Issues { get; set; } = [];

    // Heritage "Kanal Yönetimi" görünümü (T3g): yalnız ekran durumu; kararı sunucudaki kilit/aktivasyon denetimi verir.
    /// <summary>Panelde gösterilen anlar ve kurtarma formu bu saat diliminde (otelin saat dilimi).</summary>
    public TimeZoneInfo HotelTimeZone { get; set; } = TimeZoneInfo.Utc;
    /// <summary>Channex'teki otel adı (yerel bağlantı kaydından; içerik senkronundan sonra dolar).</summary>
    public string? PropertyName { get; set; }
    public int ActiveRoomCount { get; set; }
    public int RoomTypeCount { get; set; }
    public int SyncedRoomTypeCount { get; set; }
    /// <summary>Odası olan ve Channex'te oda tipi + fiyat planı kimliği kayıtlı tiplerdeki aktif oda sayısı.</summary>
    public int SyncedRoomCount { get; set; }
    public int PendingJobCount { get; set; }
    public int FailedJobCount { get; set; }
    /// <summary>Gelen kutusundaki rezervasyon revizyonu → PMS rezervasyonu (uyarı satırlarından bağlantı için).</summary>
    public Dictionary<string, int> ReservationByReference { get; set; } = new(StringComparer.Ordinal);

    public bool ContentDone => SyncedRoomTypeCount > 0;
    public bool PushDone => State?.LastFullPushAt != null;
    /// <summary>Tam doğrulama ya da kişi başı planlarda ana kişi fiyatıyla tam doğrulama ("full_primary").</summary>
    public bool VerifyDone => ChannexReadbackResult.IsVerified(State?.LastReadbackStatus);
    /// <summary>Son geri okumanın rozeti: metin ve ton (ok / warn / danger); geri okuma yoksa null.</summary>
    public (string Text, string Tone)? ReadbackBadge => State?.LastReadbackStatus switch
    {
        null => null,
        "full" => ("Tam doğrulandı", "ok"),
        ChannexReadbackResult.FullPrimaryKey => ("Tam doğrulandı (ana kişi fiyatı)", "ok"),
        "partial" => ("Kısmi doğrulandı", "warn"),
        "failed" => ("Doğrulama başarısız", "danger"),
        var other => (other, "warn")
    };
    /// <summary>full_primary rozetinin kısa bilgi notu.</summary>
    public string? ReadbackBadgeNote => State?.LastReadbackStatus == ChannexReadbackResult.FullPrimaryKey
        ? "Channex okumada yalnız ana kişi sayısının fiyatını gösteriyor; diğer kişi fiyatları gönderildi ama API'den okunamıyor." : null;
    /// <summary>Rezervasyon akışı 25 dakikadan uzun süredir okunmadı (aktifken).</summary>
    public bool FeedStale => PlatformActive && State?.LastFeedPollAt is DateTime poll && poll < DateTime.UtcNow.AddMinutes(-25);

    public DateTime HotelTime(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), HotelTimeZone);
}


public sealed record ChannelOwnerBooking(int ReservationId, string Channel, string Label,
    DateTime Arrival, DateTime Departure, string Status)
{
    /// <summary>Durum rozetinin tonu: Yeni → info, Değişti → warning, İptal edildi → danger.</summary>
    public string StatusTone => Status switch { "Değişti" => "warning", "İptal edildi" => "danger", _ => "info" };
}
public sealed record ChannelOwnerIssue(int Id, int? ReservationId, string Text);
