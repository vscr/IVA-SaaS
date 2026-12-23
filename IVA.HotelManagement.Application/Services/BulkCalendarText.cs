using System.Globalization;
using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Application.Services;

/// <summary>
/// Fiyat ve Satış Takvimi metinleri (14.11.2026): onay özeti ve kayıt bildirimi aynı sade dili kullanır
/// ("Bungalov 1 · 23–30 Kasım", "Fiyat: 2.500–2.800 ₺ → 3.000 ₺", "12 gün satışa kapanacak").
/// </summary>
public static class BulkCalendarText
{
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    public static string Money(decimal value) => value.ToString("#,0.##", Tr) + " ₺";

    /// <summary>"23 Kasım", "23–30 Kasım", "28 Kasım – 3 Aralık"; yıl bu yıldan farklıysa sona eklenir.</summary>
    public static string Range(DateTime start, DateTime end, DateTime today)
    {
        start = start.Date; end = end.Date;
        var year = end.Year != today.Year || start.Year != end.Year;
        string Day(DateTime d, bool month, bool withYear) =>
            d.Day.ToString(CultureInfo.InvariantCulture) + (month ? " " + d.ToString("MMMM", Tr) : "") + (withYear ? " " + d.Year.ToString(CultureInfo.InvariantCulture) : "");
        if (start == end) return Day(start, true, year);
        if (start.Year == end.Year && start.Month == end.Month) return $"{start.Day}–{Day(end, true, year)}";
        if (start.Year == end.Year) return $"{Day(start, true, false)} – {Day(end, true, year)}";
        return $"{Day(start, true, true)} – {Day(end, true, true)}";
    }

    /// <summary>Oda adları (en fazla üç; fazlası "5 oda").</summary>
    public static string Rooms(IReadOnlyList<string> names) =>
        names.Count is > 0 and <= 3 ? string.Join(", ", names) : $"{names.Count} oda";

    public static string Title(IReadOnlyList<string> roomNames, DateTime start, DateTime end, DateTime today) =>
        $"{Rooms(roomNames)} · {Range(start, end, today)}";

    public static string Summary(BulkCalendarPreviewLine line)
    {
        var where = line.RoomCount > 1 ? $"{line.RoomCount} odada toplam " : "";
        switch (line.Action)
        {
            case BulkCalendarAction.SetPrice:
                var old = line.OldPriceMin == line.OldPriceMax
                    ? Money(line.OldPriceMin ?? 0)
                    : $"{(line.OldPriceMin ?? 0).ToString("#,0.##", Tr)}–{Money(line.OldPriceMax ?? 0)}";
                return $"Fiyat: {old} → {Money(line.NewPrice ?? 0)}";
            case BulkCalendarAction.Close:
                return line.Changes > 0 ? $"{where}{line.Changes} gün satışa kapanacak" : "Satışa kapanacak gün yok";
            case BulkCalendarAction.Open:
                return line.Changes > 0 ? $"{where}{line.Changes} gün satışa açılacak" : "Açılacak elle kapatılmış gün yok";
            case BulkCalendarAction.MinStay:
                return $"En az gece: {Nights(line.OldNights)} → {Night(line.NewNights)}";
            case BulkCalendarAction.MaxStay:
                return $"En çok gece: {Nights(line.OldNights)} → {Night(line.NewNights)}";
            case BulkCalendarAction.ArrivalDeparture:
                var flags = (line.ClosedToArrival, line.ClosedToDeparture) switch
                {
                    (true, true) => "giriş ve çıkış kapalı olacak",
                    (true, false) => "giriş kapalı olacak",
                    (false, true) => "çıkış kapalı olacak",
                    _ => "giriş/çıkış kapanışı kalkacak"
                };
                return $"{line.DayCount} günde {flags}";
            case BulkCalendarAction.StopSell:
                return line.StopSell ? $"{line.DayCount} günde satış durdurulacak" : $"{line.DayCount} günde satış durdurması kalkacak";
            default:
                return "";
        }
    }

    public static IEnumerable<string> Notes(BulkCalendarPreviewLine line)
    {
        switch (line.Action)
        {
            case BulkCalendarAction.SetPrice:
                if (line.ReplacesSeasons) yield return $"{line.SeasonNights} gecede kayıtlı sezon fiyatının yerini alacak.";
                if (line.Changes == 0) yield return "Fiyat zaten bu; değişiklik olmayacak.";
                break;
            case BulkCalendarAction.Close:
                var skipped = new List<string>();
                if (line.SkippedReserved > 0) skipped.Add($"{line.SkippedReserved} rezervasyonlu");
                if (line.SkippedAlreadyClosed > 0) skipped.Add($"{line.SkippedAlreadyClosed} zaten kapalı");
                if (line.SkippedPast > 0) skipped.Add($"{line.SkippedPast} geçmiş");
                if (skipped.Count > 0) yield return "Atlanacak: " + string.Join(", ", skipped) + " gün.";
                break;
            case BulkCalendarAction.Open:
                if (line.StaysClosed > 0) yield return $"{line.StaysClosed} gün Booking/Airbnb takviminden kapalı; bu günler açılmaz.";
                break;
            case BulkCalendarAction.MinStay:
            case BulkCalendarAction.MaxStay:
                if (line.Changes == 0) yield return "Kural zaten bu; değişiklik olmayacak.";
                break;
            case BulkCalendarAction.ArrivalDeparture:
                if (line.CurrentlyOn > 0) yield return $"Şu an {line.CurrentlyOn} günde giriş/çıkış kapanışı var.";
                break;
            case BulkCalendarAction.StopSell:
                if (line.CurrentlyOn > 0) yield return $"Şu an {line.CurrentlyOn} günde satış durdurulmuş.";
                break;
        }
    }

    private static string Night(int? value) => value is int n ? $"{n} gece" : "kural yok";

    private static string Nights(IReadOnlyList<int?> values) => values.Count switch
    {
        0 => "kural yok",
        <= 3 => string.Join(", ", values.Select(Night)),
        _ => $"{Night(values[0])} … {Night(values[^1])}"
    };
}
