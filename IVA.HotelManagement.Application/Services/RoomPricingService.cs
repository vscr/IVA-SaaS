using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;

namespace IVA.HotelManagement.Application.Services;

public class RoomPricingService : IRoomPricingService
{
    private readonly IRoomPricingRepository _pricingRepository;
    private readonly IRoomRepository _roomRepository;

    public RoomPricingService(IRoomPricingRepository pricingRepository, IRoomRepository roomRepository)
    {
        _pricingRepository = pricingRepository;
        _roomRepository = roomRepository;
    }

    public async Task<List<RoomPricingListDto>> GetAllPricingsAsync()
    {
        var rooms = await _roomRepository.GetAllActiveAsync();
        var result = new List<RoomPricingListDto>();

        foreach (var room in rooms)
        {
            var pricings = await _pricingRepository.GetByRoomIdAsync(room.Id);
            result.Add(new RoomPricingListDto
            {
                RoomId = room.Id,
                RoomName = room.Name,
                RoomCode = room.RoomCode,
                BasePrice = room.BasePrice,
                Pricings = pricings.Select(p => new RoomPricingDto
                {
                    Id = p.Id,
                    RoomId = p.RoomId,
                    RoomIds = new List<int> { p.RoomId },
                    StartDate = p.StartDate,
                    EndDate = p.EndDate,
                    Price = p.Price,
                    SeasonName = p.SeasonName,
                    RoomName = room.Name,
                    RoomCode = room.RoomCode
                }).ToList()
            });
        }

        return result;
    }

    public async Task<RoomPricingDto?> GetForEditAsync(int id)
    {
        var pricing = await _pricingRepository.GetByIdAsync(id);
        if (pricing == null) return null;

        var room = await _roomRepository.GetByIdAsync(pricing.RoomId);

        return new RoomPricingDto
        {
            Id = pricing.Id,
            RoomId = pricing.RoomId,
            RoomIds = new List<int> { pricing.RoomId },
            StartDate = pricing.StartDate,
            EndDate = pricing.EndDate,
            Price = pricing.Price,
            SeasonName = pricing.SeasonName,
            RoomName = room?.Name,
            RoomCode = room?.RoomCode
        };
    }

    public async Task<(bool Success, string? Error)> CreateAsync(RoomPricingDto dto)
    {
        if (dto.EndDate.Date < dto.StartDate.Date)
            return (false, "Bitiş tarihi başlangıçtan önce olamaz (bitiş günü dahil; tek gece için ikisi aynı gün).");

        var selectedRoomIds = dto.RoomIds?.Where(id => id > 0).Distinct().ToList() ?? new List<int>();
        if (selectedRoomIds.Count == 0 && dto.RoomId > 0)
            selectedRoomIds.Add(dto.RoomId);

        if (selectedRoomIds.Count == 0)
            return (false, "En az bir oda seçmelisiniz.");

        await using var gate = await _pricingRepository.AcquireChannexMutationLockAsync();

        var overlappingRooms = new List<string>();
        foreach (var roomId in selectedRoomIds)
        {
            var hasOverlap = await _pricingRepository.HasOverlapAsync(roomId, dto.StartDate, dto.EndDate);
            if (hasOverlap)
            {
                var room = await _roomRepository.GetByIdAsync(roomId);
                overlappingRooms.Add(room == null ? $"Oda #{roomId}" : $"{room.Name} ({room.RoomCode})");
            }
        }

        if (overlappingRooms.Any())
        {
            return (false, "Seçilen tarih aralığında fiyat tanımı olan odalar var: " + string.Join(", ", overlappingRooms));
        }

        var pricings = selectedRoomIds.Select(roomId => new RoomPricing
        {
            RoomId = roomId,
            StartDate = dto.StartDate,
            EndDate = dto.EndDate,
            Price = dto.Price,
            SeasonName = dto.SeasonName
        }).ToList();

        await _pricingRepository.CreateRangeAsync(pricings);
        return (true, selectedRoomIds.Count == 1 ? null : $"{selectedRoomIds.Count} oda için sezon fiyatı eklendi.");
    }

    public async Task<(bool Success, string? Error)> UpdateAsync(RoomPricingDto dto)
    {
        if (!dto.Id.HasValue) return (false, "ID bulunamadı.");

        await using var gate = await _pricingRepository.AcquireChannexMutationLockAsync();

        var pricing = await _pricingRepository.GetByIdAsync(dto.Id.Value);
        if (pricing == null) return (false, "Fiyat kaydı bulunamadı.");

        if (dto.EndDate.Date < dto.StartDate.Date)
            return (false, "Bitiş tarihi başlangıçtan önce olamaz (bitiş günü dahil; tek gece için ikisi aynı gün).");

        var hasOverlap = await _pricingRepository.HasOverlapAsync(dto.RoomId, dto.StartDate, dto.EndDate, dto.Id);
        if (hasOverlap)
            return (false, "Bu oda için seçilen tarih aralığında zaten bir fiyat tanımı var.");

        pricing.RoomId = dto.RoomId;
        pricing.StartDate = dto.StartDate;
        pricing.EndDate = dto.EndDate;
        pricing.Price = dto.Price;
        pricing.SeasonName = dto.SeasonName;

        await _pricingRepository.UpdateAsync(pricing);
        return (true, null);
    }

    public async Task<(bool Success, string? Error)> DeleteAsync(int id)
    {
        await using var gate = await _pricingRepository.AcquireChannexMutationLockAsync();
        var pricing = await _pricingRepository.GetByIdAsync(id);
        if (pricing == null) return (false, "Fiyat kaydı bulunamadı.");

        await _pricingRepository.DeleteAsync(pricing);
        return (true, null);
    }

    public async Task<(bool Success, string? Error)> DeleteBulkAsync(List<int> ids)
    {
        var selectedIds = ids?.Where(id => id > 0).Distinct().ToList() ?? new List<int>();
        if (selectedIds.Count == 0)
            return (false, "Silmek için en az bir fiyat kaydı seçmelisiniz.");

        await using var gate = await _pricingRepository.AcquireChannexMutationLockAsync();

        var pricings = await _pricingRepository.GetByIdsAsync(selectedIds);
        if (pricings.Count == 0)
            return (false, "Silinecek fiyat kaydı bulunamadı.");

        await _pricingRepository.DeleteRangeAsync(pricings);
        return (true, $"{pricings.Count} sezon fiyatı silindi.");
    }

    public async Task<decimal> GetPriceForDateAsync(int roomId, DateTime date)
    {
        var pricing = await _pricingRepository.GetActivePricingAsync(roomId, date);
        if (pricing != null) return pricing.Price;

        var room = await _roomRepository.GetByIdAsync(roomId);
        return room?.BasePrice ?? 0;
    }

    // Misafir oda bedeli (rezervasyon teklifi ve kaydı bunu kullanır). 22.11.2026: toplam kırılımdan gelir — Sezon ve takvim
    // sayfasındaki "Fiyatı dene" aynı kırılımı gösterir; hesap tek yerde, sonuç eskisiyle aynı (gece fiyatları + ekstra kişi).
    public async Task<decimal> CalculateTotalPriceAsync(int roomId, DateTime checkIn, DateTime checkOut, int guestCount = 1) =>
        (await CalculateBreakdownAsync(roomId, checkIn, checkOut, guestCount))?.Total ?? 0;

    public async Task<RoomPriceBreakdown?> CalculateBreakdownAsync(int roomId, DateTime checkIn, DateTime checkOut, int guestCount = 1)
    {
        var room = await _roomRepository.GetByIdAsync(roomId);
        if (room == null) return null;

        int nightCount = (checkOut - checkIn).Days;
        var nights = new List<RoomPriceNight>();

        // Her gece: o geceyi kapsayan sezon (GetPriceForDateAsync ile aynı kural), yoksa odanın temel fiyatı.
        for (var date = checkIn; date < checkOut; date = date.AddDays(1))
        {
            var pricing = await _pricingRepository.GetActivePricingAsync(roomId, date);
            nights.Add(pricing != null
                ? new RoomPriceNight(date, pricing.Price, true, pricing.SeasonName)
                : new RoomPriceNight(date, room.BasePrice, false, null));
        }

        // Ekstra kişi ücreti
        int extraGuests = guestCount - room.BaseGuestCount;
        decimal extraTotal = 0;
        if (extraGuests > 0 && room.ExtraGuestPrice > 0)
        {
            extraTotal = extraGuests * room.ExtraGuestPrice * nightCount;
        }

        return new RoomPriceBreakdown(room.Id, room.Name, room.BasePrice, room.BaseGuestCount, room.ExtraGuestPrice,
            room.PriceIncludesBreakfast, nights, Math.Max(0, extraGuests), extraTotal);
    }
}
