using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>Rezervasyon fiyatının nereden geldiği; dondurulmuş plan bilgisi yoksa ne yazılacağını belirler.</summary>
public enum ReservationPriceOrigin
{
    /// <summary>Misafir sitesi ya da panel (Standart ya da seçilen plan dondurulur).</summary>
    Own = 0,
    /// <summary>OTA / kanal yöneticisi / iCal: fiyatı kanal belirler; plan yalnız Channex eşlemesi varsa dondurulur.</summary>
    Channel = 1,
    /// <summary>Acente portalı: acente fiyatı, kahvaltı seçimiyle.</summary>
    Agency = 2
}

/// <summary>
/// Panelde rezervasyonun "Fiyat planı" satırı (15.11.2026): "Standart · Oda + Kahvaltı", "Esnek · Yarım Pansiyon",
/// "Kanal fiyatı", "Acente fiyatı · Sadece Oda". Detay sayfası ve listenin açılır detayı bu tek hesabı kullanır.
/// Pansiyon adı <see cref="BoardTypes.TurkishName"/> (Yeni Rezervasyon'daki plan seçimiyle aynı sözcükler); plan adı
/// pansiyon adıyla aynıysa tekrar yazılmaz. Misafir e-postası/PDF kendi (çok dilli) satırlarını kullanır.
/// </summary>
public static class ReservationPlanText
{
    public const string Label = "Fiyat planı";
    public const string StandardName = "Standart";
    public const string ChannelName = "Kanal fiyatı";
    public const string AgencyName = "Acente fiyatı";
    public const string LegacyBreakfast = "Kahvaltı dahil";

    /// <summary>
    /// Kaydın kaynağı. Acente: acente bağlı ya da kaynak "Agency". Kanal: Channex/iCal içe aktarımı ya da OTA kaynağı
    /// (Booking/Airbnb/Hotels). Panelden OTA kaynağıyla girilen kayıt pansiyon tipini dondurduğu için yine "Standart" yazar.
    /// </summary>
    public static ReservationPriceOrigin OriginOf(string? source, int? agencyId, string? externalId, string? importOwner)
    {
        if (agencyId != null || source == ReservationSources.Agency) return ReservationPriceOrigin.Agency;
        if (!string.IsNullOrWhiteSpace(importOwner)
            || externalId?.StartsWith("channex:", StringComparison.OrdinalIgnoreCase) == true
            || source is ReservationSources.Booking or ReservationSources.Airbnb or ReservationSources.Hotels)
            return ReservationPriceOrigin.Channel;
        return ReservationPriceOrigin.Own;
    }

    /// <summary>
    /// Plan adı. Dondurulmuş ad varsa o; pansiyon tipi dondurulmuşsa (sitenin/panelin Standart fiyatı) "Standart";
    /// ikisi de yoksa kaynağa göre "Kanal fiyatı" / "Acente fiyatı" / eski kayıtta "Standart".
    /// </summary>
    public static string PlanName(string? ratePlanName, BoardType? board, ReservationPriceOrigin origin)
    {
        if (!string.IsNullOrWhiteSpace(ratePlanName)) return ratePlanName.Trim();
        if (board != null) return StandardName;
        return origin switch
        {
            ReservationPriceOrigin.Channel => ChannelName,
            ReservationPriceOrigin.Agency => AgencyName,
            _ => StandardName
        };
    }

    /// <summary>
    /// Pansiyon adı. Dondurulmuş tip varsa onun adı; acente kaydında kahvaltı seçimi (portal açıkça sorar); eski kayıtta
    /// yalnız kahvaltı işaretliyse "Kahvaltı dahil". Bilinmiyorsa (kanal, kahvaltısız eski kayıt) null — uydurulmaz.
    /// </summary>
    public static string? BoardName(BoardType? board, bool breakfastIncluded, ReservationPriceOrigin origin)
    {
        if (board is { } b) return BoardTypes.TurkishName(b);
        if (origin == ReservationPriceOrigin.Agency) return BoardTypes.TurkishName(BoardTypes.Standard(breakfastIncluded));
        return breakfastIncluded ? LegacyBreakfast : null;
    }

    /// <summary>Dondurulmuş tipin kısa açıklaması ("Kahvaltı ve akşam yemeği"); tip yoksa null.</summary>
    public static string? BoardDescription(BoardType? board) =>
        board is { } b ? BoardTypes.TurkishDescription(b) : null;

    /// <summary>Tek satır: plan adı ve (plan adıyla aynı değilse) pansiyon adı, " · " ile.</summary>
    public static string Line(string? ratePlanName, BoardType? board, bool breakfastIncluded, ReservationPriceOrigin origin)
    {
        var plan = PlanName(ratePlanName, board, origin);
        var boardName = BoardName(board, breakfastIncluded, origin);
        return boardName == null || string.Equals(boardName, plan, StringComparison.CurrentCultureIgnoreCase)
            ? plan
            : plan + RatePlanSummary.Separator + boardName;
    }

    /// <summary>Takvim bilgi penceresindeki satırın etiketi (26.11.2026).</summary>
    public const string PackageLabel = "Paket";

    /// <summary>
    /// Takvim bilgi penceresinin "Paket" satırı (26.11.2026): önce pansiyon, sonra plan ("Oda + Kahvaltı · Esnek").
    /// Yeni eşleme yok: pansiyon <see cref="BoardName"/>, plan <see cref="PlanName"/>; tipi boş ve kahvaltısı işaretli eski
    /// kayıt (acente değil) <see cref="BoardTypes.DescribeTurkish"/> metniyle "Kahvaltı dahil (eski kayıt)" yazar.
    /// </summary>
    public static string Package(string? ratePlanName, BoardType? board, bool breakfastIncluded, ReservationPriceOrigin origin)
    {
        var plan = PlanName(ratePlanName, board, origin);
        var boardName = board == null && breakfastIncluded && origin != ReservationPriceOrigin.Agency
            ? BoardTypes.DescribeTurkish(null, true)
            : BoardName(board, breakfastIncluded, origin);
        return boardName == null || string.Equals(boardName, plan, StringComparison.CurrentCultureIgnoreCase)
            ? plan
            : boardName + RatePlanSummary.Separator + plan;
    }
}
