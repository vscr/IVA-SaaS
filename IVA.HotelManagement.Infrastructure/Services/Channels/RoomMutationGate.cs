using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services.Channels;

public static class RoomMutationGate
{
    public static async Task<IAsyncDisposable?> AcquireAsync(ApplicationDbContext db)
    {
        if (!db.Database.IsNpgsql()) return null;
        var gate = new ChannexDatabaseLock(db);
        await gate.AcquireAsync(CancellationToken.None);
        return gate;
    }
}
