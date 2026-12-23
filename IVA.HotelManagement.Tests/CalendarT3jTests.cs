using System.Text.Json;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Controllers.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Heritage Doluluk Takvimi (tasarım T3j): tek gün ve toplu kapat/aç oda kilidi altında rezervasyonlu/kapalı/geçmiş geceyi atlar
// (Heritage B-05/B-16; hedefte tek gün kapatma önceden dolu geceyi de kapatabiliyordu), açma yalnız Manuel kapatmayı kaldırır ve
// çok günlük satırı böler; gün detayı kişi sayısı, kaynak ve aynı gün çıkış + giriş için tam adları taşır; otel ayrımı.
public sealed class CalendarT3jTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Kapat_ac_kurallari_gun_detayi_ve_otel_ayrimi()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var d = DateTime.Today.AddDays(10);
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            platform.Tenants.AddRange(new Tenant { Id = a, Slug = "cal-a", Name = "A", IsActive = true },
                new Tenant { Id = b, Slug = "cal-b", Name = "B", IsActive = true });
            await platform.SaveChangesAsync();

            int roomB;
            await using (var hotelB = new ApplicationDbContext(options, new TestTenant(b)))
            {
                var room = new Room { Name = "Başka", RoomCode = "B1", Capacity = 2, BasePrice = 500, IsActive = true };
                hotelB.Rooms.Add(room);
                await hotelB.SaveChangesAsync();
                roomB = room.Id;
            }

            await using var db = new ApplicationDbContext(options, new TestTenant(a));
            var r1 = new Room { Name = "Deniz", RoomCode = "101", Capacity = 3, BasePrice = 1000, IsActive = true };
            var r2 = new Room { Name = "Bahçe", RoomCode = "102", Capacity = 3, BasePrice = 1000, IsActive = true };
            db.Rooms.AddRange(r1, r2);
            await db.SaveChangesAsync();
            db.Reservations.AddRange(
                Booking(r1.Id, d.AddDays(-2), d, "Çıkan Misafir", ReservationSources.Booking, 3),
                Booking(r1.Id, d, d.AddDays(2), "Giren Misafir", ReservationSources.Direct, 2),
                Booking(r2.Id, d, d.AddDays(1), "İptal", ReservationSources.Direct, 1, ReservationStatus.Cancelled));
            await db.SaveChangesAsync();

            var cache = new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), new TestTenant(a));
            var controller = Controller(db, cache);

            // Tek gün: dolu gece kapatılmaz; iptal edilmiş rezervasyonun gecesi kapatılır; ikinci kez "zaten kapalı".
            Assert.Equal("Bu gecede rezervasyon var; tarih kapatılamaz.", Message(await controller.BlockDate(r1.Id, d)));
            Assert.True(Success(await controller.BlockDate(r2.Id, d)));
            Assert.Equal("Bu tarih zaten kapalı.", Message(await controller.BlockDate(r2.Id, d)));
            Assert.Equal("Geçmiş tarih blokelanamaz.", Message(await controller.BlockDate(r2.Id, DateTime.Today.AddDays(-1))));

            // Toplu: iki oda × 4 gün; r1'in iki rezervasyonlu gecesi ve r2'nin zaten kapalı günü atlanır.
            var range = await controller.BlockRange([r1.Id, r2.Id], d, d.AddDays(3));
            Assert.True(Success(range));
            Assert.Equal("5 gün kapatıldı. Atlanan: 2 rezervasyonlu, 1 zaten kapalı.", Message(range));
            Assert.Equal("Bitiş tarihi başlangıçtan önce olamaz.", Message(await controller.BlockRange([r1.Id], d.AddDays(2), d)));
            Assert.Equal("En az bir oda seçin.", Message(await controller.BlockRange([], d, d)));
            // Başka otelin odası seçilemez (tenant filtresi).
            Assert.False(Success(await controller.BlockRange([roomB], d, d)));

            // Aç: yalnız seçilen gece; çok günlük Manuel satır bölünür; iCal kapatmasına dokunulmaz.
            db.BlockedDates.Add(new BlockedDate { RoomId = r2.Id, StartDate = d.AddDays(5), EndDate = d.AddDays(8), Source = "Manual" });
            db.BlockedDates.Add(new BlockedDate { RoomId = r2.Id, StartDate = d.AddDays(9), EndDate = d.AddDays(10), Source = "Airbnb" });
            await db.SaveChangesAsync();
            Assert.True(Success(await controller.UnblockDate(r2.Id, d.AddDays(6))));
            Assert.Equal("Manuel bloke bulunamadı.", Message(await controller.UnblockDate(r2.Id, d.AddDays(9))));
            var r2Blocks = await db.BlockedDates.AsNoTracking().Where(x => x.RoomId == r2.Id && x.StartDate >= d.AddDays(5))
                .OrderBy(x => x.StartDate).Select(x => new { x.StartDate, x.EndDate, x.Source }).ToListAsync();
            Assert.Equal(new[] { (d.AddDays(5), d.AddDays(6), "Manual"), (d.AddDays(7), d.AddDays(8), "Manual"), (d.AddDays(9), d.AddDays(10), "Airbnb") },
                r2Blocks.Select(x => (x.StartDate, x.EndDate, x.Source)));
            var opened = await controller.UnblockRange([r1.Id, r2.Id], d, d.AddDays(3));
            Assert.Equal("6 günün kapatması kaldırıldı.", Message(opened));
            Assert.Equal("Bu aralıkta kaldırılacak manuel kapatma bulunamadı.", Message(await controller.UnblockRange([r1.Id], d, d.AddDays(3))));

            // Gün detayı: giriş günü kişi sayısı + kaynak; aynı gün çıkış + giriş tam adları; misafir tarafında yok.
            var calendar = new CalendarService(db, cache);
            var month = await calendar.GetAdminMonthCalendarAsync(d.Year, d.Month);
            var day = month.Rooms.Single(r => r.RoomId == r1.Id).Days.Single(x => x.Date.Date == d);
            Assert.Equal("checkin-checkout", day.Status);
            Assert.Equal((2, ReservationSources.Direct), (day.GuestCount, day.Source));
            Assert.Equal("↑ Çıkan Misafir (çıkış) / ↓ Giren Misafir (giriş)", day.FullGuestLabel);
            var stay = month.Rooms.Single(r => r.RoomId == r1.Id).Days.SingleOrDefault(x => x.Date.Date == d.AddDays(-1));
            if (stay != null) Assert.Equal((3, ReservationSources.Booking), (stay.GuestCount, stay.Source));
            var publicMonth = await calendar.GetPublicRoomCalendarAsync(r1.Id, d.Year, d.Month);
            Assert.All(publicMonth.Days, x => Assert.Null(x.GuestCount ?? (object?)x.Source ?? x.FullGuestLabel));
        }
        finally
        {
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private static CalendarController Controller(ApplicationDbContext db, TenantMemoryCache cache)
    {
        var services = new ServiceCollection()
            .AddSingleton<IRoomCalendarBulkService>(new RoomCalendarBulkService(db, new TenantAvailabilityCache(cache)))
            .BuildServiceProvider();
        return new CalendarController(null!, null!, null!, null!, null!, null!, db)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestServices = services } }
        };
    }

    private static JsonElement Body(IActionResult result) => JsonSerializer.SerializeToElement(Assert.IsType<JsonResult>(result).Value);
    private static bool Success(IActionResult result) => Body(result).GetProperty("success").GetBoolean();
    private static string? Message(IActionResult result) =>
        Body(result).TryGetProperty("message", out var m) ? m.GetString() : null;

    private static Reservation Booking(int roomId, DateTime checkIn, DateTime checkOut, string name, string source, int guests,
        ReservationStatus status = ReservationStatus.Confirmed) => new()
    {
        RoomId = roomId, CheckInDate = checkIn, CheckOutDate = checkOut, GuestName = name, GuestCount = guests, Status = status,
        Source = source, Currency = "TL", TotalPrice = 2000, PaymentMethod = PaymentMethods.Cash
    };

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}
