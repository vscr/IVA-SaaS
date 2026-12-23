using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.DTOs;

/// <summary>
/// Rezervasyonda seçilen bir ek hizmet (rezervasyon anındaki ad ve fiyatla, dondurulmuş).
/// Rezervasyon listesinin açılır detayı kullanır (Heritage T3b).
/// </summary>
public sealed class ReservationExtraServiceLineDto
{
    public string Name { get; set; } = string.Empty;
    public ExtraServicePricingType PricingType { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal TotalAmount { get; set; }

    /// <summary>Panel için fiyatlandırma açıklaması (Türkçe). Hesap yalnız yetişkin sayar (ExtraServicePrice.StayAmount).</summary>
    public string PricingText => PricingType == ExtraServicePricingType.PerPersonPerNight
        ? $"Yetişkin başı / gece ₺{IVA.HotelManagement.Core.Helpers.MoneyFormat.Display(UnitPrice)}"
        : "Sabit (tek seferlik)";
}
