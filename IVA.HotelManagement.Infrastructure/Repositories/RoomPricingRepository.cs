using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Repositories;

public class RoomPricingRepository : IRoomPricingRepository
{
    private readonly ApplicationDbContext _context;

    public RoomPricingRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<IAsyncDisposable?> AcquireChannexMutationLockAsync()
    {
        if (!_context.Database.IsNpgsql()) return null;
        var gate = new ChannexDatabaseLock(_context);
        await gate.AcquireAsync(CancellationToken.None);
        return gate;
    }

    public async Task<List<RoomPricing>> GetByRoomIdAsync(int roomId)
    {
        return await _context.RoomPricings
            .Where(rp => rp.RoomId == roomId)
            .OrderBy(rp => rp.StartDate)
            .ToListAsync();
    }

    public async Task<RoomPricing?> GetByIdAsync(int id)
    {
        return await _context.RoomPricings.FindAsync(id);
    }

    public async Task<List<RoomPricing>> GetByIdsAsync(List<int> ids)
    {
        if (ids == null || ids.Count == 0)
            return new List<RoomPricing>();

        return await _context.RoomPricings
            .Where(rp => ids.Contains(rp.Id))
            .ToListAsync();
    }

    public async Task<RoomPricing?> GetActivePricingAsync(int roomId, DateTime date)
    {
        return await _context.RoomPricings
            .Where(rp => rp.RoomId == roomId && rp.StartDate <= date && rp.EndDate >= date)
            .FirstOrDefaultAsync();
    }

    public async Task<RoomPricing> CreateAsync(RoomPricing pricing)
    {
        await _context.RoomPricings.AddAsync(pricing);
        await _context.SaveChangesAsync();
        return pricing;
    }

    public async Task CreateRangeAsync(List<RoomPricing> pricings)
    {
        if (pricings == null || pricings.Count == 0)
            return;

        await _context.RoomPricings.AddRangeAsync(pricings);
        await _context.SaveChangesAsync();
    }

    public async Task UpdateAsync(RoomPricing pricing)
    {
        _context.RoomPricings.Update(pricing);
        await _context.SaveChangesAsync();
    }

    public async Task DeleteAsync(RoomPricing pricing)
    {
        _context.RoomPricings.Remove(pricing);
        await _context.SaveChangesAsync();
    }

    public async Task DeleteRangeAsync(List<RoomPricing> pricings)
    {
        if (pricings == null || pricings.Count == 0)
            return;

        _context.RoomPricings.RemoveRange(pricings);
        await _context.SaveChangesAsync();
    }

    public async Task<bool> HasOverlapAsync(int roomId, DateTime start, DateTime end, int? excludeId = null)
    {
        // Heritage T3d: sezon fiyatının bitiş günü DAHİLDİR (fiyat hesabı ve Channex: StartDate <= gün <= EndDate). Aynı gün biten ve
        // başlayan iki sezon o geceyi birlikte kapsar; önceki "bitiş hariç" kontrolü bunu kaçırıyor, o gecenin fiyatı belirsiz kalıyordu.
        var query = _context.RoomPricings
            .Where(rp => rp.RoomId == roomId && rp.StartDate <= end && rp.EndDate >= start);

        if (excludeId.HasValue)
            query = query.Where(rp => rp.Id != excludeId.Value);

        return await query.AnyAsync();
    }
}
