using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Interfaces;

public interface IReservationService
{
    Task<(bool Success, string? Error, int? ReservationId)> CreateReservationAsync(ReservationCreateDto dto);
    /// <summary>Creates a multi-room booking all-or-nothing: every room is locked, re-checked and inserted in one transaction.</summary>
    Task<(bool Success, string? Error, IReadOnlyList<int> ReservationIds)> CreateGroupReservationAsync(IReadOnlyList<ReservationCreateDto> rooms);
    /// <summary>All reservations of a website group booking ("GRP-…"), tenant-scoped; callers still check the token.</summary>
    Task<IReadOnlyList<ReservationConfirmDto>> GetGroupConfirmationsAsync(string groupKey);
    Task<ReservationGroupInfo> GetGroupInfoAsync(int reservationId);
    /// <summary>Heritage sihirbazı: tek ya da çok odalı kayıt; hata türü kodla döner (müsait değil, ek hizmet, fiyat planı).</summary>
    Task<(BookingQuoteCode Code, string? Error, IReadOnlyList<int> ReservationIds)> CreateBookingAsync(IReadOnlyList<ReservationCreateDto> rooms);
    /// <summary>Heritage: kayıtla AYNI hesapla fiyat dökümü; veritabanına yazmaz, kilit almaz.</summary>
    Task<BookingQuoteDto> QuoteAsync(IReadOnlyList<ReservationCreateDto> rooms);
    Task<string?> GetGuestAccessTokenAsync(int reservationId);
    Task<ReservationConfirmDto?> GetConfirmationAsync(int id);
    Task<bool> IsRoomAvailableAsync(int roomId, DateTime checkIn, DateTime checkOut);
    Task<DateTime> GetFirstAvailableCheckInAsync(int roomId, DateTime fromDate, int maxDaysToSearch = 365);
    Task<PagedResult<ReservationListDto>> GetFilteredReservationsAsync(ReservationFilterDto filter);
    /// <summary>"Ödemesi Eksik" filtresinde liste üstü özet: filtreye uyan bütün kayıtların toplam ücreti ve kalan ödemesi.</summary>
    Task<(decimal TotalPrice, decimal RemainingPayment)> GetFilteredPaymentTotalsAsync(ReservationFilterDto filter);
    Task<ReservationEditDto?> GetForEditAsync(int id);
    Task<(bool Success, string? Error)> UpdateReservationAsync(ReservationEditDto dto);
    // Decided on the current record under the room lock; FrontDesk (Staff) may only check guests in/out. expectedCurrent:
    // change only if the committed status is still that one (guest self-cancel of a pending booking).
    Task<(bool Success, string? Error)> UpdateStatusAsync(int id, ReservationStatus newStatus,
        ReservationStatusActor actor = ReservationStatusActor.Management, ReservationStatus? expectedCurrent = null);
    Task<(bool Success, string? Error)> DeleteAsync(int id);
    Task<(bool Success, string? Error)> MarkAsPaidAsync(int id, string? actor = null);
    Task<(bool Success, string? Error)> SetInvoiceIssuedAsync(int id, bool issued);
}
