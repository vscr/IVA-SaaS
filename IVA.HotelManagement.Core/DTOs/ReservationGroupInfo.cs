namespace IVA.HotelManagement.Core.DTOs;

/// <summary>Tenant kapsamındaki web rezervasyon grubunun açık odaları ve ödenmiş toplamı.</summary>
public sealed record ReservationGroupInfo(string? GroupId, IReadOnlyList<int> OpenIds, decimal PaidTotal,
    decimal RoomCardPaid = 0, decimal GroupCardPaid = 0)
{
    public bool IsGroup => GroupId != null;
}
