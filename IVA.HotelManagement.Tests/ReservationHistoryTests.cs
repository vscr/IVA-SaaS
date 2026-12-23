using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;
using F = IVA.HotelManagement.Core.Helpers.ReservationChangeFields;

namespace IVA.HotelManagement.Tests;

public sealed class ReservationHistoryTests
{
    [Fact]
    public async Task Save_changes_records_one_event_per_changed_field_without_copying_personal_values()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new ApplicationDbContext(options, SingleTenantCompatibility.CreateContext());
        var room = new Room { Name = "Oda", RoomCode = "A1", Capacity = 3, BasePrice = 1000 };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        var reservation = new Reservation
        {
            RoomId = room.Id, GuestName = "Ayşe Yılmaz", GuestPhone = "05001112233",
            GuestCount = 2, CheckInDate = DateTime.Today.AddDays(4), CheckOutDate = DateTime.Today.AddDays(6),
            Status = ReservationStatus.Pending, TotalPrice = 2000
        };
        using (ChangeActor.Begin("Resepsiyon"))
        {
            db.Reservations.Add(reservation);
            await db.SaveChangesAsync();
        }
        var created = Assert.Single(db.ReservationChanges);
        Assert.Equal((F.Created, "Resepsiyon", reservation.TenantId, reservation.Id),
            (created.Field, created.Actor, created.TenantId, created.ReservationId));

        using (ChangeActor.Begin("Müdür"))
        {
            reservation.GuestPhone = "05009998877";
            reservation.PassportNumber = "enc:secret-value";
            reservation.Notes = "Özel not";
            reservation.TotalPrice = 2200;
            reservation.InvoiceIssued = true;
            await db.SaveChangesAsync();
        }
        var changes = db.ReservationChanges.Where(c => c.Field != F.Created).ToList();
        Assert.Equal(new[] { F.Phone, F.Passport, F.Notes, F.TotalPrice, F.Invoice }.Order(),
            changes.Select(c => c.Field).Order());
        Assert.Single(changes.Select(c => c.CreatedAt).Distinct());
        Assert.All(changes, c => Assert.Equal("Müdür", c.Actor));
        Assert.DoesNotContain(changes, c => (c.OldValue + c.NewValue).Contains("0500")
            || (c.OldValue + c.NewValue).Contains("secret") || (c.OldValue + c.NewValue).Contains("Özel"));

        var history = await new ReservationHistoryService(db, new LookupService(db)).GetAsync(reservation.Id);
        Assert.Contains(history.SelectMany(h => h.Lines), line => line.Contains("Fatura kesildi"));
        Assert.Contains(history.SelectMany(h => h.Lines), line => line.Contains("Telefon değiştirildi"));
        Assert.Contains(history.SelectMany(h => h.Lines), line => line.Contains("Toplam tutar"));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task History_is_tenant_scoped_and_linked_to_the_same_tenant_reservation()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            platform.Tenants.AddRange(new Tenant { Id = a, Slug = "history-a", Name = "A" },
                new Tenant { Id = b, Slug = "history-b", Name = "B" });
            await platform.SaveChangesAsync();
            int reservationId;
            await using (var hotelA = new ApplicationDbContext(options, new TestTenant(a)))
            {
                var room = new Room { Name = "A", RoomCode = "A1", Capacity = 2, BasePrice = 1000 };
                hotelA.Rooms.Add(room);
                await hotelA.SaveChangesAsync();
                var reservation = new Reservation
                {
                    RoomId = room.Id, GuestName = "Misafir", GuestCount = 1,
                    CheckInDate = DateTime.Today.AddDays(1), CheckOutDate = DateTime.Today.AddDays(2)
                };
                hotelA.Reservations.Add(reservation);
                await hotelA.SaveChangesAsync();
                reservationId = reservation.Id;
                Assert.Single(await hotelA.ReservationChanges.ToListAsync());
            }
            await using var hotelB = new ApplicationDbContext(options, new TestTenant(b));
            Assert.Empty(await hotelB.ReservationChanges.ToListAsync());
            Assert.Empty(await new ReservationHistoryService(hotelB, new LookupService(hotelB)).GetAsync(reservationId));
            // Veritabanı bileşik FK'si de B geçmişini A rezervasyonuna bağlatmamalı.
            var error = await Assert.ThrowsAsync<PostgresException>(() => hotelB.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO \"ReservationChanges\" (\"TenantId\", \"ReservationId\", \"Field\", \"CreatedAt\") VALUES ({b}, {reservationId}, {F.Status}, {DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Unspecified)})"));
            Assert.Equal("23503", error.SqlState);
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException();
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}
