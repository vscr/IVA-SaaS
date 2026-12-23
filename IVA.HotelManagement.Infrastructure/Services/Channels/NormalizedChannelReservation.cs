namespace IVA.HotelManagement.Infrastructure.Services.Channels;

/// <summary>
/// OTA'ya özgü ham payload'ın, sağlayıcıdan bağımsız içe aktarım akışına verilen normalize hali.
/// Her kanal parser'ı (Booking, ileride Airbnb/Hotels) bu tipi üretir.
/// </summary>
public sealed class NormalizedChannelReservation
{
    /// <summary>OTA rezervasyon numarası (Booking'de "id" / "Rezervasyon numarası").</summary>
    public string ExternalBookingId { get; set; } = string.Empty;

    public DateTime CheckIn { get; set; }
    public DateTime CheckOut { get; set; }

    public string GuestName { get; set; } = string.Empty;

    public int Adults { get; set; }
    public int Children { get; set; }

    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;

    /// <summary>Dış oda tipi / birim adı (Booking'de rooms[].name). Oda eşleştirmesinin anahtarı.</summary>
    public string RoomName { get; set; } = string.Empty;

    /// <summary>Kaç oda/birim (rooms[].quantity toplamı). 1'den büyükse uyarı üretilir.</summary>
    public int RoomQuantity { get; set; } = 1;

    public bool IsCancelled { get; set; }
    public string StatusRaw { get; set; } = string.Empty;

    public DateTime? BookDate { get; set; }
    public decimal? CommissionAmount { get; set; }

    /// <summary>
    /// İçerik değişikliğini tespit etmek için imza (dedup/revizyon). Alanların stabil sırayla
    /// birleştirilmiş hali; servis bunun SHA-256'sını PayloadHash olarak saklar.
    /// </summary>
    public string ContentSignature =>
        string.Join('|',
            ExternalBookingId,
            CheckIn.ToString("yyyy-MM-dd"),
            CheckOut.ToString("yyyy-MM-dd"),
            GuestName.Trim(),
            Amount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Currency,
            Adults,
            Children,
            RoomName.Trim(),
            RoomQuantity,
            CommissionAmount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
            IsCancelled ? "cancelled" : "active");
}
