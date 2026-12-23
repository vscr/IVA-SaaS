using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>Heritage KBS konaklayanları (Günlük KBS ekranı).</summary>
public interface IReservationGuestService
{
    Task<IReadOnlyList<ReservationGuestDto>> GetByReservationAsync(int reservationId);
    Task<(bool Success, string? Error)> AddAsync(ReservationGuestInputDto dto);
    /// <summary>Konaklayan bilgisini düzenler. Belge no boş bırakılırsa mevcut belge korunur.</summary>
    Task<(bool Success, string? Error)> UpdateAsync(int guestId, ReservationGuestInputDto dto);
    Task<(bool Success, string? Error)> DeleteAsync(int guestId);

    /// <summary>Bugün konaklayan, giren ya da çıkan (iptal dışı) rezervasyonlar; odaya göre.</summary>
    Task<List<ReservationListDto>> GetDailyAsync(DateTime day);

    /// <summary>Misafirin rezervasyonda verdiği kimlik/pasaport no (forma hazır gelir); verilmeyen kayıt sözlükte yoktur.</summary>
    Task<Dictionary<int, (GuestDocumentType Type, string Number)>> GetIdentityNumbersAsync(IReadOnlyCollection<int> reservationIds);
}
