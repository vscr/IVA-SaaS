using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace IVA.HotelManagement.Application.Services;

public class BlockedDateService : IBlockedDateService
{
    private readonly ApplicationDbContext _context; 
    private readonly TenantMemoryCache _cache;

    public BlockedDateService(ApplicationDbContext context, TenantMemoryCache cache)
    {
        _context = context;
        _cache = cache;
    }

    private void InvalidateAvailabilityCache(DateTime start, DateTime end, int? roomId = null)
    {
        var month = new DateTime(start.Year, start.Month, 1);
        var endMonth = new DateTime(end.Year, end.Month, 1);
        while (month <= endMonth)
        {
            _cache.Remove($"availability_overview_{month.Year}_{month.Month}");
            _cache.Remove($"public_availability_grid_{month.Year}_{month.Month}");
            if (roomId.HasValue)
                _cache.Remove($"public_room_calendar_{roomId}_{month.Year}_{month.Month}");
            month = month.AddMonths(1);
        }
    }

    public async Task<List<BlockedDate>> GetByRoomIdAsync(int roomId)
    {
        return await _context.BlockedDates
            .Where(b => b.RoomId == roomId)
            .OrderBy(b => b.StartDate)
            .ToListAsync();
    }

    public async Task<List<BlockedDate>> GetByRoomIdAndDateRangeAsync(int roomId, DateTime start, DateTime end)
    {
        return await _context.BlockedDates
            .Where(b => b.RoomId == roomId
                && b.StartDate < end
                && b.EndDate > start)
            .ToListAsync();
    }

    public async Task<bool> IsRoomBlockedAsync(int roomId, DateTime checkIn, DateTime checkOut)
    {
        return await _context.BlockedDates
            .AnyAsync(b => b.RoomId == roomId
                && b.StartDate < checkOut
                && b.EndDate > checkIn);
    }

    public async Task<BlockedDate> AddAsync(int roomId, DateTime startDate, DateTime endDate, string source = "Manual", string? externalId = null, string? notes = null)
    {
        var blocked = new BlockedDate
        {
            RoomId = roomId,
            StartDate = startDate,
            EndDate = endDate,
            Source = source,
            ExternalId = externalId,
            Notes = notes,
            CreatedAt = DateTime.Now
        };

        _context.BlockedDates.Add(blocked);
        await _context.SaveChangesAsync();
        InvalidateAvailabilityCache(startDate, endDate, roomId);
        return blocked;
    }

    public async Task DeleteAsync(int id)
    {
        var blocked = await _context.BlockedDates.FindAsync(id);
        if (blocked != null)
        {
            _context.BlockedDates.Remove(blocked);
            await _context.SaveChangesAsync();
            InvalidateAvailabilityCache(blocked.StartDate, blocked.EndDate, blocked.RoomId);
        }
    }

    public async Task DeleteByExternalIdAsync(string externalId)
    {
        var blocked = await _context.BlockedDates
            .FirstOrDefaultAsync(b => b.ExternalId == externalId);
        if (blocked != null)
        {
            _context.BlockedDates.Remove(blocked);
            await _context.SaveChangesAsync();
        }
    }

}
