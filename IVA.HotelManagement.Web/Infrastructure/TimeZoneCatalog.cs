namespace IVA.HotelManagement.Web.Infrastructure;

// Curated IANA time-zone ids with friendly Turkish labels for the platform dropdown. IANA ids resolve on
// both Windows (ICU, .NET 6+) and Linux. The stored value is the IANA id (DST-aware) — never a fixed
// offset. The displayed offset is the CURRENT offset (so DST zones read correctly right now).
public static class TimeZoneCatalog
{
    private static readonly (string Id, string Label)[] Curated =
    {
        ("Europe/Istanbul", "Türkiye — İstanbul"),
        ("Europe/Nicosia", "Kıbrıs — Lefkoşa"),
        ("Europe/London", "Birleşik Krallık — Londra"),
        ("Europe/Berlin", "Almanya — Berlin"),
        ("Europe/Paris", "Fransa — Paris"),
        ("Europe/Amsterdam", "Hollanda — Amsterdam"),
        ("Europe/Madrid", "İspanya — Madrid"),
        ("Europe/Rome", "İtalya — Roma"),
        ("Europe/Athens", "Yunanistan — Atina"),
        ("Europe/Moscow", "Rusya — Moskova"),
        ("Asia/Baku", "Azerbaycan — Bakü"),
        ("Asia/Tbilisi", "Gürcistan — Tiflis"),
        ("Asia/Dubai", "BAE — Dubai"),
        ("Asia/Riyadh", "Suudi Arabistan — Riyad"),
        ("Asia/Tehran", "İran — Tahran"),
        ("Asia/Jerusalem", "İsrail — Kudüs"),
        ("Africa/Cairo", "Mısır — Kahire"),
        ("America/New_York", "ABD — New York"),
        ("America/Chicago", "ABD — Chicago"),
        ("America/Los_Angeles", "ABD — Los Angeles"),
        ("UTC", "UTC — Eşgüdümlü Evrensel Zaman"),
    };

    public sealed record Option(string Id, string Label);

    // Options for the dropdown. Always includes the tenant's current id even if it is not curated, so a
    // valid saved value is preserved (never silently reset to Istanbul).
    public static IReadOnlyList<Option> Options(string? current)
    {
        var list = new List<Option>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, label) in Curated)
        {
            if (!TryOffset(id, out var offset)) continue; // skip ids the runtime cannot resolve
            list.Add(new Option(id, $"{label} ({offset})"));
            seen.Add(id);
        }
        current = current?.Trim();
        if (!string.IsNullOrEmpty(current) && !seen.Contains(current))
        {
            var label = TryOffset(current, out var off) ? $"{current} ({off})" : current;
            list.Insert(0, new Option(current, label)); // keep the existing selection usable
        }
        return list;
    }

    // "Bu otelde şu an: 14:35" style preview, or null if the id cannot be resolved.
    public static string? CurrentTimeLabel(string? id)
    {
        try
        {
            var tz = TimeZoneInfo.FindSystemTimeZoneById((id ?? "").Trim());
            return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz).ToString("dd.MM.yyyy HH:mm");
        }
        catch { return null; }
    }

    private static bool TryOffset(string id, out string offset)
    {
        offset = "";
        try
        {
            var tz = TimeZoneInfo.FindSystemTimeZoneById(id);
            var o = tz.GetUtcOffset(DateTimeOffset.UtcNow);
            offset = $"UTC{(o.Ticks < 0 ? "-" : "+")}{Math.Abs(o.Hours):00}:{Math.Abs(o.Minutes):00}";
            return true;
        }
        catch { return false; }
    }
}
