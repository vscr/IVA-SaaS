using System.Globalization;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using Microsoft.AspNetCore.Mvc.Rendering;

namespace IVA.HotelManagement.Web.Infrastructure;

/// <summary>
/// Rezervasyon listesinin (/Admin/ReservationManagement) adreslerini tek yerden kurar (Heritage T3b).
/// Hızlı filtre çipleri, seçili filtre etiketlerinin "kaldır" bağlantıları, sıralama, sayfalama,
/// Excel dışa aktarımı ve Detay/Düzenle'ye taşınan dönüş adresi aynı parametre kümesini kullanır;
/// böylece bir filtreyi değiştirmek diğerlerini sıfırlamaz. Değerler her zaman URL-kodlanır.
/// <para>Kural: filtre değişince sayfa numarası taşınmaz (ilk sayfaya dönülür); sıralama korunur.</para>
/// </summary>
public sealed class ReservationListQuery
{
    public const string ListPath = "/Admin/ReservationManagement";

    private static readonly CultureInfo Tr = new("tr-TR");

    // Sıra, adresteki parametre sırasıdır (okunabilirlik için sabit).
    private static readonly string[] FilterKeys =
    [
        "SearchTerm", "RoomId", "Status", "Source", "PaymentStatus", "DateFrom", "DateTo",
        "ExcludeCancelled", "OverdueCheckout", "CheckoutToday", "CurrentlyStaying"
    ];

    private readonly ReservationFilterDto _filter;
    private readonly Dictionary<string, string?> _values;
    private readonly IReadOnlyList<SelectListItem> _rooms, _statuses, _sources, _paymentStatuses;

    public ReservationListQuery(ReservationFilterDto? filter,
        IReadOnlyList<SelectListItem>? rooms = null, IReadOnlyList<SelectListItem>? statuses = null,
        IReadOnlyList<SelectListItem>? sources = null, IReadOnlyList<SelectListItem>? paymentStatuses = null)
    {
        _filter = filter ?? new ReservationFilterDto();
        _rooms = rooms ?? [];
        _statuses = statuses ?? [];
        _sources = sources ?? [];
        _paymentStatuses = paymentStatuses ?? [];

        _values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["SearchTerm"] = string.IsNullOrWhiteSpace(_filter.SearchTerm) ? null : _filter.SearchTerm.Trim(),
            ["RoomId"] = _filter.RoomId?.ToString(CultureInfo.InvariantCulture),
            ["Status"] = ((int?)_filter.Status)?.ToString(CultureInfo.InvariantCulture),
            ["Source"] = string.IsNullOrEmpty(_filter.Source) ? null : _filter.Source,
            ["PaymentStatus"] = ((int?)_filter.PaymentStatus)?.ToString(CultureInfo.InvariantCulture),
            ["DateFrom"] = _filter.DateFrom?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["DateTo"] = _filter.DateTo?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["ExcludeCancelled"] = _filter.ExcludeCancelled == true ? "true" : null,
            ["OverdueCheckout"] = _filter.OverdueCheckout == true ? "true" : null,
            ["CheckoutToday"] = _filter.CheckoutToday == true ? "true" : null,
            ["CurrentlyStaying"] = _filter.CurrentlyStaying == true ? "true" : null,
        };
    }

    public string SortBy => string.IsNullOrEmpty(_filter.SortBy) ? "CreatedAt" : _filter.SortBy;
    public string SortDir => _filter.SortDir == "asc" ? "asc" : "desc";

    /// <summary>Arama dahil herhangi bir filtre etkin mi (boş sonuç ile "hiç kayıt yok" ayrımı).</summary>
    public bool HasAnyFilter => _values.Values.Any(v => v != null);

    public bool IsTodayCheckIn =>
        _filter.DateFrom?.Date == DateTime.Today && _filter.DateTo?.Date == DateTime.Today;

    /// <summary>
    /// Ayrıntılı bölümdeki (oda, durum, kaynak, ödeme, tarih) filtrelerden hızlı çiple
    /// karşılanmayanların sayısı. Sıfırdan büyükse bölüm açık gelir.
    /// </summary>
    public int AdvancedCount =>
        (_filter.RoomId.HasValue ? 1 : 0)
        + (_filter.Status.HasValue && _filter.Status != ReservationStatus.Pending ? 1 : 0)
        + (string.IsNullOrEmpty(_filter.Source) ? 0 : 1)
        + (_filter.PaymentStatus.HasValue && _filter.PaymentStatus != PaymentFilterOption.Incomplete ? 1 : 0)
        + ((_filter.DateFrom.HasValue || _filter.DateTo.HasValue) && !IsTodayCheckIn ? 1 : 0);

    /// <summary>Liste adresi: mevcut filtreler + sıralama, verilen alanlar değiştirilmiş/silinmiş.</summary>
    public string Url(IReadOnlyDictionary<string, string?>? overrides = null, int? page = null,
        string? sortBy = null, string? sortDir = null) =>
        Build(ListPath, overrides, page, sortBy ?? SortBy, sortDir ?? SortDir);

    public string Toggle(string key, string? onValue, bool isOn) =>
        Url(new Dictionary<string, string?> { [key] = isOn ? null : onValue });

    public string SortUrl(string column) =>
        Url(sortBy: column, sortDir: SortBy == column && SortDir == "asc" ? "desc" : "asc");

    public string PageUrl(int page) => Url(page: page);

    /// <summary>
    /// Grubun bütün odaları: diğer filtreler kaldırılır (iptal/oda/tarih filtresi grubu bölmesin),
    /// arama grup kimliğiyle yapılır, giriş tarihine göre sıralanır.
    /// </summary>
    public string GroupUrl(string groupId) =>
        Build(ListPath, FilterKeys.ToDictionary(k => k, k => k == "SearchTerm" ? groupId : null), null, "CheckInDate", "asc");

    /// <summary>Excel: aynı filtre kapsamı (sayfalama yok).</summary>
    public string ExportUrl => Build(ListPath + "/Export", null, null, SortBy, SortDir);

    /// <summary>Detay/Düzenle'ye taşınan dönüş adresi: filtreler + sıralama + bulunulan sayfa.</summary>
    public string ReturnUrl(int page) => Url(page: page);

    public string ClearUrl => ListPath;

    public sealed record ActiveFilter(string Label, string RemoveUrl);

    /// <summary>Seçili filtreler, okunabilir etiket ve yalnız kendisini kaldıran bağlantıyla.</summary>
    public IReadOnlyList<ActiveFilter> ActiveFilters()
    {
        var list = new List<ActiveFilter>();
        void Add(string label, params string[] keys) =>
            list.Add(new ActiveFilter(label, Url(keys.ToDictionary(k => k, _ => (string?)null))));

        if (_values["SearchTerm"] is { } term) Add($"Arama: “{term}”", "SearchTerm");
        if (_filter.Status is { } st) Add("Durum: " + Text(_statuses, _values["Status"], st.ToString()), "Status");
        if (_filter.PaymentStatus is { } ps) Add("Ödeme: " + Text(_paymentStatuses, _values["PaymentStatus"], ps.ToString()), "PaymentStatus");
        if (_filter.RoomId is { } room) Add(Text(_rooms, _values["RoomId"], "Oda #" + room), "RoomId");
        if (_filter.Source is { Length: > 0 } src) Add("Kaynak: " + Text(_sources, _values["Source"], src), "Source");

        if (IsTodayCheckIn) Add("Bugün giriş", "DateFrom", "DateTo");
        else if (_filter.DateFrom.HasValue && _filter.DateTo.HasValue)
            Add($"Giriş: {D(_filter.DateFrom.Value)} – {D(_filter.DateTo.Value)}", "DateFrom", "DateTo");
        else if (_filter.DateFrom.HasValue) Add($"Giriş: {D(_filter.DateFrom.Value)} ve sonrası", "DateFrom");
        else if (_filter.DateTo.HasValue) Add($"Giriş: {D(_filter.DateTo.Value)} ve öncesi", "DateTo");

        if (_filter.OverdueCheckout == true) Add("Gecikmiş çıkış", "OverdueCheckout");
        if (_filter.CheckoutToday == true) Add("Bugün çıkış", "CheckoutToday");
        if (_filter.CurrentlyStaying == true) Add("Konaklayanlar", "CurrentlyStaying");
        if (_filter.ExcludeCancelled == true) Add("İptaller hariç", "ExcludeCancelled");
        return list;
    }

    private static string D(DateTime d) => d.ToString("dd.MM.yyyy", Tr);

    private static string Text(IReadOnlyList<SelectListItem> items, string? value, string fallback) =>
        items.FirstOrDefault(i => i.Value == value)?.Text ?? fallback;

    private string Build(string path, IReadOnlyDictionary<string, string?>? overrides, int? page, string sortBy, string sortDir)
    {
        var pairs = new List<string>();
        if (page is > 1) pairs.Add("Page=" + page.Value.ToString(CultureInfo.InvariantCulture));
        foreach (var key in FilterKeys)
        {
            var value = overrides != null && overrides.TryGetValue(key, out var o) ? o : _values[key];
            if (!string.IsNullOrEmpty(value)) pairs.Add(key + "=" + Uri.EscapeDataString(value));
        }
        pairs.Add("SortBy=" + Uri.EscapeDataString(sortBy));
        pairs.Add("SortDir=" + Uri.EscapeDataString(sortDir));
        return path + "?" + string.Join("&", pairs);
    }
}
