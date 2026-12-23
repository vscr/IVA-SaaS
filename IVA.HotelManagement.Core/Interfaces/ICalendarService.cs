using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Core.Interfaces;

public interface ICalendarService
{
    /// <summary>
    /// Admin: Tüm odaların aylık takvimini getirir (misafir bilgileri dahil)
    /// </summary>
    Task<CalendarMonthDto> GetAdminMonthCalendarAsync(int year, int month);

    /// <summary>
    /// Müşteri: Tek bir odanın aylık müsaitlik takvimini getirir (sadece doluluk + fiyat)
    /// </summary>
    Task<CalendarRoomMonthDto> GetPublicRoomCalendarAsync(int roomId, int year, int month);

    Task<string> GenerateICalAsync(string roomCode);

    Task<AvailabilityOverviewDto> GetAvailabilityOverviewAsync(int year, int month);

    /// <summary>Heritage sihirbazı: misafire açık oda × gün müsaitlik ve gecelik taban fiyat (kişisel bilgi yok).</summary>
    Task<AvailabilityGridDto> GetPublicAvailabilityGridAsync(DateTime from, int days, string? langCode = null);
}
