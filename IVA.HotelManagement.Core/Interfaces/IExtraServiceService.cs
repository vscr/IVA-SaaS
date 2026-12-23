using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;

namespace IVA.HotelManagement.Core.Interfaces;

public interface IExtraServiceService
{
    // ===== Admin: ExtraService CRUD =====
    Task<List<ExtraServiceDto>> GetAllAsync();
    Task<ExtraServiceDto?> GetByIdAsync(int id);
    Task<int> CreateAsync(ExtraServiceDto dto);
    /// <summary>Hizmeti oluşturur ve verilen odalarda aynı fiyatla sunar (tek kayıt; oda başına fiyat sonra RoomAssign'da değişir).</summary>
    Task<int> CreateAsync(ExtraServiceDto dto, IReadOnlyCollection<int> roomIds, decimal price);
    Task UpdateAsync(ExtraServiceDto dto);
    /// <summary>Rezervasyonda kullanılmış hizmet silinmez (geçmiş korunur); sonuç kullanım sayısını taşır.</summary>
    Task<ExtraServiceDeleteResult> DeleteAsync(int id);
    /// <summary>Hizmeti pasife alır (misafire gösterilmez, rezervasyon geçmişi kalır). Bulunamazsa false.</summary>
    Task<bool> DeactivateAsync(int id);

    // ===== Admin: Odaya atama =====
    Task<List<RoomExtraServiceDto>> GetByRoomIdAsync(int roomId);
    Task AssignToRoomAsync(int roomId, int extraServiceId, decimal price);
    Task UpdateRoomAssignmentAsync(int roomExtraServiceId, decimal price);
    Task RemoveFromRoomAsync(int roomExtraServiceId);

    // ===== Public: Rezervasyon formu =====
    Task<List<RoomExtraServiceDto>> GetActiveByRoomIdAsync(int roomId);
    Task<bool> AnyActiveRoomAssignmentAsync();
}

/// <summary>Ek hizmet silme sonucu: bulunamadı, silindi ya da N rezervasyonda kullanıldığı için silinmedi.</summary>
public sealed record ExtraServiceDeleteResult(bool Found, bool Deleted, int ReservationCount)
{
    public static readonly ExtraServiceDeleteResult Missing = new(false, false, 0);
    public static readonly ExtraServiceDeleteResult Removed = new(true, true, 0);
    public static ExtraServiceDeleteResult InUse(int reservations) => new(true, false, reservations);
}
