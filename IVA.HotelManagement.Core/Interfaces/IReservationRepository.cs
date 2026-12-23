using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;

namespace IVA.HotelManagement.Core.Interfaces;

public interface IReservationRepository
{
    Task<bool> HasConflictAsync(int roomId, DateTime checkIn, DateTime checkOut, int? excludeReservationId = null);
    Task<Reservation> CreateAsync(Reservation reservation);
    Task<Reservation?> GetByIdAsync(int id);
    Task<Reservation?> GetByIdWithRoomAsync(int id);
    Task<(List<Reservation> Items, int TotalCount)> GetFilteredAsync(ReservationFilterDto filter);
    Task<(decimal TotalPrice, decimal RemainingPayment)> GetFilteredPaymentTotalsAsync(ReservationFilterDto filter);
    Task UpdateAsync(Reservation reservation);
    Task DeleteAsync(Reservation reservation);
    Task SaveChangesAsync();
}
