using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.DTOs;

/// <summary>Heritage: rezervasyon teklifinin/kaydının hata türü; sihirbaz koda göre davranır.</summary>
public enum BookingQuoteCode
{
    Ok,
    Invalid,
    /// <summary>Oda bu tarihlerde artık müsait değil ya da kalış kuralına uymuyor.</summary>
    Unavailable,
    /// <summary>Seçilen ek hizmet artık bu odada sunulmuyor.</summary>
    ExtraServiceUnavailable,
    /// <summary>Seçilen fiyat planı pasif/silinmiş.</summary>
    RatePlanUnavailable
}

/// <summary>
/// Misafir sihirbazının fiyat dökümü (Heritage <c>QuoteAsync</c>). Kayıtla AYNI hesaptan
/// (<c>ReservationService.BuildReservationAsync</c>) çıkar: ekranda görülen ile kaydedilen ayrışmaz.
/// </summary>
public sealed class BookingQuoteDto
{
    public bool Success => Code == BookingQuoteCode.Ok;
    public BookingQuoteCode Code { get; init; }
    public string? Error { get; init; }
    public decimal Total { get; init; }
    /// <summary>Bütün odaların ortak planı; odalar farklı planda ise null (oda satırlarına bakılır).</summary>
    public ActiveRatePlan? RatePlan { get; init; }
    /// <summary>Ortak planın koşul metni (Standart'ta ya da odalar farklı planda ise null).</summary>
    public string? PolicyText { get; init; }
    public IReadOnlyList<BookingQuoteRoomDto> Rooms { get; init; } = Array.Empty<BookingQuoteRoomDto>();

    public static BookingQuoteDto Fail(BookingQuoteCode code, string? error) => new() { Code = code, Error = error };
}

public sealed class BookingQuoteRoomDto
{
    public int RoomId { get; init; }
    public string RoomName { get; init; } = string.Empty;
    public int GuestCount { get; init; }
    public int ChildCount { get; init; }
    public IReadOnlyList<int> ChildAges { get; init; } = Array.Empty<int>();
    public int Nights { get; init; }
    /// <summary>Oda bedeli (plan yüzdesi uygulanmış, çocuk ücreti ve ek hizmetler hariç).</summary>
    public decimal RoomPrice { get; init; }
    public decimal ChildFee { get; init; }
    public decimal Total { get; init; }
    /// <summary>Bu odanın fiyat planı (Standart'ta null) ve koşul metni; grupta odalar farklı plan seçebilir.</summary>
    public ActiveRatePlan? RatePlan { get; init; }
    /// <summary>Bu odanın pansiyon tipi (plan tipi, boşsa odanın Standart tipi); kayda bu dondurulur.</summary>
    public BoardType Board { get; init; }
    public string? PolicyText { get; init; }
    /// <summary>Bu odanın çözülmüş koşulu (son ücretsiz iptal günü dahil); kayda dondurulanla aynı hesap. Plan seçiliyse
    /// ön ödeme plana göre düzeltilmiştir. Oda detayı tarih seçilince bunu gösterir.</summary>
    public ResolvedCancellationPolicyDto? Policy { get; init; }
    public IReadOnlyList<SelectedExtraServiceDto> ExtraServices { get; init; } = Array.Empty<SelectedExtraServiceDto>();
}
