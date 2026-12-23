using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.DTOs;

/// <summary>Yalnız fiyat önerisinin okuduğu, tenant kapsamlı kayıt ve hizmet fiyatları.</summary>
public sealed class ReservationRepriceContextDto
{
    public ReservationStatus Status { get; init; }
    public string Currency { get; init; } = "TL";
    public string Source { get; init; } = "";
    public int? AgencyId { get; init; }
    public string? ExternalId { get; init; }
    public string? ImportOwner { get; init; }
    public string? RatePlanName { get; init; }
    public decimal TotalPrice { get; init; }
    public decimal PaidAmount { get; init; }
    public List<ReservationExtraServiceLineDto> ExtraServices { get; init; } = [];
}
