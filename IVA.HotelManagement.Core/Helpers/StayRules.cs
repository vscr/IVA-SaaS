using IVA.HotelManagement.Core.Entities;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Heritage: kalış kurallarının (en az/en çok gece, giriş/çıkış kapalı gün, satışı durdurulan gece) tek hesabı. Gece kuralları
/// GİRİŞ GÜNÜNE göre uygulanır: giriş günü bir kuralın [başlangıç, bitiş] aralığındaysa (bitiş dahil) konaklama en az / en çok o
/// kadar gece olmalı. Kural yoksa en az 1 gece, en çok sınırsız. Satışı durdurulan gece (stop sell) konaklamanın HERHANGİ bir
/// gecesiyse (giriş dahil, çıkış hariç) konaklama satılamaz.
/// Misafir ekranı ve acente zorunlu uygular; panel uyarır, yetkili geçebilir. Channex oda tipine odaların en sıkı
/// değeri, kanal kısıtıyla birleştirilerek gider (<c>ChannexSyncService</c>).
/// </summary>
public static class StayRules
{
    /// <summary>Formda girilebilecek en büyük en az gece.</summary>
    public const int MaxMinNights = 90;

    /// <summary>Formda girilebilecek en büyük en çok gece.</summary>
    public const int MaxMaxNights = 365;

    /// <summary>Girişi <paramref name="checkIn"/> olan konaklamanın en az gece sayısı (kural yoksa 1).</summary>
    public static int MinNightsFor(IEnumerable<StayRestriction> rules, int roomId, DateTime checkIn)
    {
        var day = checkIn.Date;
        var min = 1;
        foreach (var r in rules)
            if (r.RoomId == roomId && r.StartDate.Date <= day && r.EndDate.Date >= day && r.MinNights > min)
                min = r.MinNights;
        return min;
    }

    /// <summary>Girişi <paramref name="checkIn"/> olan konaklamanın en çok gece sayısı (kural yoksa null; birden çoksa en küçüğü).</summary>
    public static int? MaxNightsFor(IEnumerable<StayRestriction> rules, int roomId, DateTime checkIn)
    {
        var day = checkIn.Date;
        int? max = null;
        foreach (var r in rules)
            if (r.RoomId == roomId && r.StartDate.Date <= day && r.EndDate.Date >= day && r.MaxNights is int nights
                && (max == null || nights < max))
                max = nights;
        return max;
    }

    /// <summary>Konaklama kurala uymuyorsa gereken gece sayısı, uyuyorsa null.</summary>
    public static int? Shortfall(int minNights, DateTime checkIn, DateTime checkOut) =>
        (checkOut.Date - checkIn.Date).Days < minNights ? minNights : null;

    /// <summary>Konaklama en çok gece kuralını aşıyorsa izin verilen gece sayısı, uyuyorsa null.</summary>
    public static int? Excess(int? maxNights, DateTime checkIn, DateTime checkOut) =>
        maxNights is int max && (checkOut.Date - checkIn.Date).Days > max ? max : null;

    /// <summary>Panel uyarısı (yetkili onaylayıp geçebilir).</summary>
    public static string PanelWarning(string roomName, int minNights, DateTime checkIn) =>
        $"{roomName} için {checkIn:dd.MM.yyyy} girişinde en az {minNights} gece kuralı var.";

    // ===== Giriş/çıkış kapalı günler, satışı durdurulan geceler =====

    /// <summary>Oda o gün girişe kapalı mı.</summary>
    public static bool ArrivalClosed(IEnumerable<StayDayClosure> closures, int roomId, DateTime day) =>
        closures.Any(c => c.RoomId == roomId && c.Date.Date == day.Date && c.ClosedToArrival);

    /// <summary>Oda o gün çıkışa kapalı mı.</summary>
    public static bool DepartureClosed(IEnumerable<StayDayClosure> closures, int roomId, DateTime day) =>
        closures.Any(c => c.RoomId == roomId && c.Date.Date == day.Date && c.ClosedToDeparture);

    /// <summary>Odanın o gecesi satışa kapalı mı (stop sell).</summary>
    public static bool StopSold(IEnumerable<StayDayClosure> closures, int roomId, DateTime night) =>
        closures.Any(c => c.RoomId == roomId && c.Date.Date == night.Date && c.StopSell);

    /// <summary>Konaklamanın [giriş, çıkış) gecelerinden satışı durdurulan ilki; yoksa null.</summary>
    public static DateTime? FirstStopSellNight(IEnumerable<StayDayClosure> closures, int roomId, DateTime checkIn, DateTime checkOut)
    {
        DateTime? first = null;
        foreach (var c in closures)
            if (c.RoomId == roomId && c.StopSell && c.Date.Date >= checkIn.Date && c.Date.Date < checkOut.Date
                && (first == null || c.Date.Date < first))
                first = c.Date.Date;
        return first;
    }

    /// <summary>Konaklamanın tüm kalış kurallarına (en az/en çok gece, giriş/çıkış kapalı gün, satış durdurma) göre denetimi.</summary>
    public static StayRuleCheck Check(IEnumerable<StayRestriction> rules, IEnumerable<StayDayClosure> closures,
        int roomId, DateTime checkIn, DateTime checkOut)
    {
        var ruleList = rules as IReadOnlyCollection<StayRestriction> ?? rules.ToList();
        var closureList = closures as IReadOnlyCollection<StayDayClosure> ?? closures.ToList();
        return new StayRuleCheck(checkIn.Date, checkOut.Date, MinNightsFor(ruleList, roomId, checkIn),
            ArrivalClosed(closureList, roomId, checkIn), DepartureClosed(closureList, roomId, checkOut),
            MaxNightsFor(ruleList, roomId, checkIn), FirstStopSellNight(closureList, roomId, checkIn, checkOut));
    }

    /// <summary>
    /// Misafir/acente hatası (istek dilinde): önce satış durdurma, sonra giriş, çıkış, en az gece, en çok gece; kurala uyuyorsa null.
    /// <paramref name="text"/> çeviri anahtarı + Türkçe yedek alır.
    /// </summary>
    public static string? GuestError(StayRuleCheck check, string roomName, Func<string, string, string> text)
    {
        if (check.StopSellNight is DateTime night)
            return string.Format(text("reservation.err.stop_sell", "{0} için {1} gecesi satışa kapalı."),
                roomName, night.ToString("dd.MM.yyyy"));
        if (check.ArrivalClosed)
            return string.Format(text("reservation.err.closed_arrival", "{0} için {1} tarihinde giriş yapılamaz."),
                roomName, check.CheckIn.ToString("dd.MM.yyyy"));
        if (check.DepartureClosed)
            return string.Format(text("reservation.err.closed_departure", "{0} için {1} tarihinde çıkış yapılamaz."),
                roomName, check.CheckOut.ToString("dd.MM.yyyy"));
        if (check.Shortfall is int minNights)
            return string.Format(text("reservation.err.min_stay", "{0} için bu tarihlerde en az {1} gece konaklama gerekir."),
                roomName, minNights);
        if (check.Excess is int maxNights)
            return string.Format(text("reservation.err.max_stay", "{0} için bu tarihlerde en fazla {1} gece konaklanabilir."),
                roomName, maxNights);
        return null;
    }

    /// <summary>Panel uyarısı: ihlal edilen her kural bir cümle; kural ihlali yoksa null.</summary>
    public static string? PanelWarning(string roomName, StayRuleCheck check)
    {
        if (check.Ok) return null;
        var parts = new List<string>();
        if (check.StopSellNight is DateTime night) parts.Add($"{roomName} {night:dd.MM.yyyy} gecesi satışa kapalı (satış durduruldu).");
        if (check.ArrivalClosed) parts.Add($"{roomName} {check.CheckIn:dd.MM.yyyy} günü girişe kapalı.");
        if (check.DepartureClosed) parts.Add($"{roomName} {check.CheckOut:dd.MM.yyyy} günü çıkışa kapalı.");
        if (check.Shortfall is int min) parts.Add(PanelWarning(roomName, min, check.CheckIn));
        if (check.Excess is int max) parts.Add($"{roomName} için {check.CheckIn:dd.MM.yyyy} girişinde en çok {max} gece kuralı var.");
        return string.Join(" ", parts);
    }
}

/// <summary>
/// Bir konaklamanın kalış kuralı denetimi. <see cref="Ok"/> değilse misafir ve acente geçemez,
/// panel uyarır. Önce satış durdurma, sonra giriş, çıkış, en az gece, en çok gece raporlanır.
/// <see cref="MaxNights"/> null = en çok gece kuralı yok; <see cref="StopSellNight"/> konaklamanın satışı durdurulan ilk gecesi.
/// </summary>
public sealed record StayRuleCheck(DateTime CheckIn, DateTime CheckOut, int MinNights, bool ArrivalClosed, bool DepartureClosed,
    int? MaxNights = null, DateTime? StopSellNight = null)
{
    /// <summary>En az gece kuralına uymuyorsa gereken gece sayısı.</summary>
    public int? Shortfall => StayRules.Shortfall(MinNights, CheckIn, CheckOut);

    /// <summary>En çok gece kuralını aşıyorsa izin verilen gece sayısı.</summary>
    public int? Excess => StayRules.Excess(MaxNights, CheckIn, CheckOut);

    /// <summary>Konaklamanın bir gecesi satışa kapalı mı.</summary>
    public bool StopSell => StopSellNight != null;

    public bool Ok => !ArrivalClosed && !DepartureClosed && Shortfall == null && Excess == null && StopSellNight == null;
}
