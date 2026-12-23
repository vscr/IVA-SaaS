using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Web.Models;

/// <summary>
/// Acente A-a (16.11.2026): paneldeki tek "Acenteler" sayfası (/Admin/Agency). Üstte onay bekleyen acente talepleri,
/// altında acente listesi, adresle açılan çekmece (?id=12&amp;tab=fiyat, ?new=1). Aynı model hem tam sayfayı hem de
/// kısmi kayıt yanıtını (_AgencyWorkspace) çizer.
/// </summary>
public sealed class AgencyPageModel
{
    public const string Path = "/Admin/Agency";

    /// <summary>Çekmece sekmeleri (adres anahtarı, ad). Yönetici olmayan yalnız Bilgiler/Rezervasyonlar/Ekstre'yi görür.</summary>
    public static readonly IReadOnlyList<(string Key, string Label)> Tabs =
    [
        ("bilgi", "Bilgiler"), ("fiyat", "Fiyatlar"), ("kullanici", "Kullanıcılar"), ("rezervasyon", "Rezervasyonlar"), ("ekstre", "Ekstre")
    ];

    public static readonly IReadOnlyList<(string Key, string Label)> ReservationLists =
    [
        ("yaklasan", "Yaklaşan"), ("gecmis", "Geçmiş"), ("iptal", "İptal")
    ];

    private static readonly HashSet<string> AdminOnlyTabs = ["fiyat", "kullanici"];

    /// <summary>Acente ekleme, düzenleme, kullanıcı ve fiyat işleri yalnız Admin'dedir.</summary>
    public bool CanManage { get; set; }
    public TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Utc;
    public DateTime NowUtc { get; set; } = DateTime.UtcNow;
    public DateTime Today { get; set; } = DateTime.Today;

    public List<AgencyRequestDto> Requests { get; set; } = new();
    public IReadOnlyDictionary<int, string> Versions { get; set; } = new Dictionary<int, string>();
    public int? Highlight { get; set; }

    public List<AgencySummaryDto> Agencies { get; set; } = new();
    /// <summary>JS kapalıyken liste süzgeci (adres: ?q=&amp;durum=aktif|pasif).</summary>
    public string? Query { get; set; }
    public string Status { get; set; } = "tumu";

    public AgencyDrawerModel? Drawer { get; set; }

    /// <summary>Kısmi kayıt yanıtı: düzen sayfası yok, bildirim bloğu yanıtın içinde.</summary>
    public bool IsPartialResult { get; set; }

    public static string NormalizeTab(string? tab, bool canManage)
    {
        var key = Tabs.Any(t => t.Key == tab) ? tab! : "bilgi";
        return !canManage && AdminOnlyTabs.Contains(key) ? "bilgi" : key;
    }

    public static bool TabVisible(string key, bool canManage) => canManage || !AdminOnlyTabs.Contains(key);

    public static string NormalizeList(string? list) => ReservationLists.Any(l => l.Key == list) ? list! : "yaklasan";

    public static string Url(int? id = null, string? tab = null, string? list = null, DateTime? from = null, DateTime? to = null, bool isNew = false)
    {
        var query = new List<string>();
        if (isNew) query.Add("new=1");
        if (id is { } value) query.Add("id=" + value);
        if (id != null && !string.IsNullOrEmpty(tab) && tab != "bilgi") query.Add("tab=" + tab);
        if (id != null && !string.IsNullOrEmpty(list) && list != "yaklasan") query.Add("liste=" + list);
        if (id != null && from != null) query.Add("from=" + from.Value.ToString("yyyy-MM-dd"));
        if (id != null && to != null) query.Add("to=" + to.Value.ToString("yyyy-MM-dd"));
        return query.Count == 0 ? Path : Path + "?" + string.Join("&", query);
    }

    public DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone);

    /// <summary>"2 saat önce" biçiminde geçen süre (onay kartı).</summary>
    public static string Ago(DateTime utc, DateTime nowUtc)
    {
        var span = nowUtc - DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        if (span < TimeSpan.FromMinutes(1)) return "az önce";
        if (span < TimeSpan.FromHours(1)) return $"{(int)span.TotalMinutes} dakika önce";
        if (span < TimeSpan.FromDays(1)) return $"{(int)span.TotalHours} saat önce";
        if (span < TimeSpan.FromDays(30)) return $"{(int)span.TotalDays} gün önce";
        return $"{(int)(span.TotalDays / 30)} ay önce";
    }
}

public sealed class AgencyDrawerModel
{
    public bool IsNew { get; set; }
    public string Tab { get; set; } = "bilgi";
    public string List { get; set; } = "yaklasan";
    public AgencyDto? Agency { get; set; }
    public AgencySummaryDto? Summary { get; set; }
    /// <summary>Bilgiler formu (doğrulama hatasında gönderilen değerlerle yeniden çizilir).</summary>
    public AgencyCreateDto Form { get; set; } = new() { IsActive = true };
    /// <summary>Yeni acentenin ilk kullanıcısı (şifre geri yazılmaz).</summary>
    public string? UserName { get; set; }
    public string? UserPhone { get; set; }
    public List<RoomListDto> Rooms { get; set; } = new();
    public AgencyReservationGroupsDto Reservations { get; set; } = new();
    public AgencyStatementDto? Statement { get; set; }
    public int ReservationCount { get; set; }

    public string Url => IsNew ? AgencyPageModel.Url(isNew: true)
        : AgencyPageModel.Url(Agency?.Id, Tab, Tab == "rezervasyon" ? List : null,
            Tab == "ekstre" ? Statement?.From : null, Tab == "ekstre" ? Statement?.To : null);
}
