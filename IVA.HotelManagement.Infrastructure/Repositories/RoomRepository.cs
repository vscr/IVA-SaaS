using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Repositories;

public class RoomRepository : IRoomRepository
{
    private readonly ApplicationDbContext _context;

    public RoomRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public Task<IAsyncDisposable?> AcquireChannexMutationLockAsync() => RoomMutationGate.AcquireAsync(_context);

    public async Task<IEnumerable<Room>> GetAllActiveAsync()
    {
        return await _context.Rooms
            .Where(r => r.IsActive)
            .Include(r => r.Images.OrderBy(i => i.DisplayOrder)) 
            .Include(r => r.RoomType).ThenInclude(t => t!.Translations).ThenInclude(tr => tr.Language)
            .OrderBy(r => r.RoomCode)
            .ToListAsync();
    }

    public async Task<Room?> GetByIdAsync(int id)
    {
        return await _context.Rooms
            .FirstOrDefaultAsync(r => r.Id == id);
    }

    public async Task<Room?> GetByIdWithReservationsAsync(int id)
    {
        return await _context.Rooms
            .Include(r => r.Reservations
                .Where(res => res.Status != Core.Enums.ReservationStatus.Cancelled && res.Status != Core.Enums.ReservationStatus.NoShow
                           && res.CheckOutDate >= DateTime.Today))
            .Include(r => r.Images.OrderBy(i => i.DisplayOrder))  
            .Include(r => r.RoomType).ThenInclude(t => t!.Translations).ThenInclude(tr => tr.Language)
            .FirstOrDefaultAsync(r => r.Id == id);
    }

    public async Task<bool> ExistsAsync(int id)
    {
        return await _context.Rooms.AnyAsync(r => r.Id == id);
    }

    public async Task<IEnumerable<Room>> GetAllAsync()
    {
        return await _context.Rooms
            .Include(r => r.RoomType)
            .OrderBy(r => r.RoomCode)
            .ToListAsync();
    }

    public async Task UpdateAsync(Room room)
    {
        _context.Rooms.Update(room);
        await _context.SaveChangesAsync();
    }

    public async Task<Room?> GetByIdWithImagesAsync(int id)
    {
        return await _context.Rooms
            .Include(r => r.Images.OrderBy(i => i.DisplayOrder))
            .FirstOrDefaultAsync(r => r.Id == id);
    }

    public async Task<Room> CreateAsync(Room room)
    {
        await _context.Rooms.AddAsync(room);
        await _context.SaveChangesAsync();
        return room;
    }

    public async Task<bool> RoomCodeExistsAsync(string roomCode, int? excludeId = null)
    {
        var query = _context.Rooms.Where(r => r.RoomCode == roomCode);
        if (excludeId.HasValue)
            query = query.Where(r => r.Id != excludeId.Value);
        return await query.AnyAsync();
    }
}
