using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantJobTests
{
    [Theory]
    [InlineData(null, 24)]
    [InlineData("6", 6)]
    [InlineData("720", 720)]
    [InlineData("0", 24)]
    [InlineData("-2", 24)]
    [InlineData("2147483647", 24)]
    [InlineData("bozuk", 24)]
    public async Task AgencyExpiryUsesOwnApprovalWindowAndKeepsProtectedReservations(string? value, int hours)
    {
        await using var host = await Host();
        var now = DateTime.UtcNow;
        foreach (var tenant in new[] { A, B })
        {
            await using var scope = host.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(tenant);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var room = new Room { Name = "Room", RoomCode = "101" };
            var agency = new Agency { Name = "Agency" };
            Reservation Stay(string name, ReservationStatus status = ReservationStatus.Pending, decimal paid = 0) =>
                new() { Room = room, Agency = agency, GuestName = name, GuestCount = 2, CheckInDate = DateTime.Today.AddDays(3),
                    CheckOutDate = DateTime.Today.AddDays(5), Status = status, PaymentMethod = PaymentMethods.Cash, PaidAmount = paid };
            var rows = new[]
            {
                Stay("expired"), Stay("boundary"), Stay("confirmed", ReservationStatus.Confirmed),
                Stay("paid", paid: 50), Stay("review"), Stay("hotel"), Stay("open-session")
            };
            rows[5].PaymentMethod = PaymentMethods.PayAtHotel;
            db.Reservations.AddRange(rows);
            await db.SaveChangesAsync();
            foreach (var row in rows)
                row.CreatedAt = now.AddHours(-hours).AddSeconds(-1);
            rows[1].CreatedAt = now.AddHours(-hours);
            db.Payments.AddRange(
                new Payment { ReservationId = rows[4].Id, Status = "ReviewRequired", Amount = 100, ConversationId = Guid.NewGuid().ToString("N") },
                new Payment { ReservationId = rows[6].Id, Status = "Pending", Amount = 100, ConversationId = Guid.NewGuid().ToString("N") });
            if (value != null) db.SiteSettings.Add(new() { Key = AgencyApprovalTimeout.SettingKey, Value = tenant == A ? value : "720" });
            await db.SaveChangesAsync();
        }

        await host.GetRequiredService<TenantJobDispatcher>().RunAsync("agency-expiry", async (sp, ct) =>
        {
            var job = new ReservationExpiryJob(sp.GetRequiredService<ApplicationDbContext>(), sp.GetRequiredService<ISiteSettingService>(),
                sp.GetRequiredService<TenantAvailabilityCache>(), NullLogger<ReservationExpiryJob>.Instance, new AgencyClock(now));
            await job.RunAsync(ct);
            await job.RunAsync(ct);
        }, default);

        foreach (var tenant in new[] { A, B })
        {
            await using var scope = host.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(tenant);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var rows = await db.Reservations.AsNoTracking().ToDictionaryAsync(r => r.GuestName);
            var shouldExpire = tenant == A || value == null || hours == 720;
            Assert.Equal(shouldExpire ? ReservationStatus.Cancelled : ReservationStatus.Pending, rows["expired"].Status);
            Assert.Equal(shouldExpire ? ReservationStatus.Cancelled : ReservationStatus.Pending, rows["hotel"].Status);
            Assert.Equal(ReservationStatus.Pending, rows["boundary"].Status);
            Assert.Equal(ReservationStatus.Confirmed, rows["confirmed"].Status);
            foreach (var name in new[] { "paid", "review", "open-session" })
                Assert.Equal(ReservationStatus.Pending, rows[name].Status);
            Assert.Empty(await db.NotificationOutbox.ToListAsync());
        }
    }

    private sealed class AgencyClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(now, DateTimeKind.Utc));
    }
}
