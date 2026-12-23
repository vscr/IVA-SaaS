using System.Globalization;

namespace IVA.HotelManagement.Web.Models;

/// <summary>
/// Oda detayından rezervasyona taşınan seçim. Sayfaya adreste
/// tarih/kişi ile gelindiyse (ör. arama sonucundan) "Rezervasyon Yap" bağlantısı
/// bunları taşır; takvimden aralık seçilince JS aynı parametreleri günceller.
/// Değerler doğrulanmış gelir: geçersiz olan boş bırakılır. Çocuk yaşları ("3,8") yalnız çocuk sayısıyla tutuyorsa
/// tutulur (sihirbazın PrefillAges kuralı); sihirbaz yaşları otelin yaş bandına göre ayrıca denetler.
/// </summary>
public sealed record RoomBookingPrefill(DateTime? CheckIn, DateTime? CheckOut, int? Guests, int? Children,
    IReadOnlyList<int>? ChildAges = null)
{
    public static RoomBookingPrefill From(DateTime? checkIn, DateTime? checkOut, int? guests, int? children, string? childAges = null)
    {
        var today = DateTime.Today;
        var datesValid = checkIn.HasValue && checkOut.HasValue
            && checkIn.Value.Date >= today
            && checkOut.Value.Date > checkIn.Value.Date
            && checkIn.Value.Date <= today.AddYears(2);

        var childCount = children is >= 0 and <= 12 ? children : null;
        var ages = IVA.HotelManagement.Core.Helpers.ChildPolicy.ParseAges(childAges);
        return new RoomBookingPrefill(
            datesValid ? checkIn!.Value.Date : null,
            datesValid ? checkOut!.Value.Date : null,
            guests is >= 1 and <= 12 ? guests : null,
            childCount,
            childCount is > 0 && ages != null && ages.Count == childCount ? ages : null);
    }

    public string? CheckInIso => CheckIn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public string? CheckOutIso => CheckOut?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>"&amp;checkIn=…&amp;checkOut=…&amp;guests=…&amp;children=…&amp;childAges=3,8" — oda kimliğinden sonra eklenir.</summary>
    public string QuerySuffix()
    {
        var parts = new List<string>();
        if (CheckInIso != null && CheckOutIso != null)
        {
            parts.Add("checkIn=" + CheckInIso);
            parts.Add("checkOut=" + CheckOutIso);
        }
        if (Guests.HasValue) parts.Add("guests=" + Guests.Value.ToString(CultureInfo.InvariantCulture));
        if (Children.HasValue) parts.Add("children=" + Children.Value.ToString(CultureInfo.InvariantCulture));
        if (ChildAges is { Count: > 0 })
            parts.Add("childAges=" + string.Join(",", ChildAges.Select(a => a.ToString(CultureInfo.InvariantCulture))));
        return parts.Count == 0 ? string.Empty : "&" + string.Join("&", parts);
    }
}

/// <summary>
/// Oda sayfasındaki tek rezervasyon kutusu (docs/GUEST_ROOM_CARDS.md §6): kişi seçiminin başlangıcı ve sınırları
/// (sihirbazla aynı: oda kapasitesi, odanın ve otelin çocuk sınırı). Adreste tarih geldiyse <see cref="Stay"/> ilk toplamı
/// ve koşulu taşır (StayQuote ile aynı hesap); yoksa null ve kutu genel kuralı gösterir.
/// </summary>
public sealed record RoomBookingBox(int Adults, int MaxAdults, int Children, int MaxChildren, IReadOnlyList<int> ChildAges,
    RoomStayQuote? Stay);

/// <summary>Seçilen konaklamanın teklifi (ReservationService.QuoteAsync); StayQuote JSON'u ve oda sayfası aynı kaydı kullanır.</summary>
public sealed record RoomStayQuote(bool Success, string? Code, string? Error, int Nights, int GuestCount, int ChildCount,
    decimal ChildFee, decimal Total, string? PolicyText, string? FreeUntil, bool FreeCancellationPassed)
{
    public static RoomStayQuote Failed(string code, string? error) => new(false, code, error, 0, 0, 0, 0, 0, null, null, false);
}
