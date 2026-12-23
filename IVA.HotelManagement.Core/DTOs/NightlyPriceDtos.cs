namespace IVA.HotelManagement.Core.DTOs;

/// <summary>
/// Fiyatlar sayfasının (/Admin/Prices, 23.11.2026) "Gecelik fiyat" tablosunun bir satırı: oda tipi (<see cref="TypeId"/>; tipin
/// bütün odalarına yazılır) ya da tipi olmayan oda (<see cref="RoomId"/>). Satırlar tek kayıtta, hepsi geçerliyse yazılır.
/// </summary>
public class NightlyPriceInput
{
    public int? TypeId { get; set; }
    public int? RoomId { get; set; }
    public decimal BasePrice { get; set; }
    public int BaseGuestCount { get; set; }
    public decimal ExtraGuestPrice { get; set; }
    public bool PriceIncludesBreakfast { get; set; }

}

/// <summary>Satır (0'dan) ve alan adına bağlı hata; alan boşsa satırın genel hatasıdır.</summary>
public sealed record NightlyPriceError(int Row, string Field, string Message);

public sealed record NightlyPriceResult(bool Success, IReadOnlyList<NightlyPriceError> Errors, int UpdatedRooms = 0)
{
    public static NightlyPriceResult Fail(IReadOnlyList<NightlyPriceError> errors) => new(false, errors);
}
