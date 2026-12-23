using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Heritage T3c — "Bugün" ekranı. Korunan kurallar:
//   • Yalnız bugüne dokunan kayıtlar okunur; doluluk/gelir/oda karosu yalnız Onaylı ve Konaklıyor kayıtlarla.
//   • Oda durumu: bugün çıkış + aynı gün giriş "Çıkış → Giriş", kapalı oda "Kapalı", bekleyen giriş odayı tutmaz.
//   • Onay bekleyen sayısı iş sayısıdır (web grubu tek iş); son rezervasyonlarda grup tek satır, iptal yok.
//   • "Geldi mi?" son 7 günde girişi geçmiş, hâlâ Onaylı kayıtlar; daha eskisi sorulmaz.
//   • Kasa: bugünkü defter satırlarının neti (iade/geri alma eksi), "Önceki kayıt" ve başka gün hariç.
//   • Hepsi tenant içinde: başka otelin kaydı, gideri ve tahsilatı sayılmaz.
public sealed class DashboardTodayT3cTests
{
    [Fact]
    public void Hotel_day_uses_its_own_utc_boundaries()
    {
        var istanbul = TenantTimeZone.DayBoundsUtc(new DateTime(2026, 10, 11), "Europe/Istanbul");
        Assert.Equal(new DateTime(2026, 10, 10, 21, 0, 0, DateTimeKind.Utc), istanbul.FromUtc);
        Assert.Equal(new DateTime(2026, 10, 11, 21, 0, 0, DateTimeKind.Utc), istanbul.ToUtc);

        var newYork = TenantTimeZone.DayBoundsUtc(new DateTime(2026, 11, 1), "America/New_York");
        Assert.Equal(new DateTime(2026, 11, 1, 4, 0, 0, DateTimeKind.Utc), newYork.FromUtc);
        Assert.Equal(new DateTime(2026, 11, 2, 5, 0, 0, DateTimeKind.Utc), newYork.ToUtc);

        var saoPaulo = TenantTimeZone.DayBoundsUtc(new DateTime(2018, 11, 4), "America/Sao_Paulo");
        Assert.Equal(new DateTime(2018, 11, 4, 3, 0, 0, DateTimeKind.Utc), saoPaulo.FromUtc);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Today_counts_rooms_money_and_lists_within_the_tenant()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var d = DateTime.Today;
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            platform.Tenants.AddRange(new Tenant { Id = a, Slug = "dash-a", Name = "A", IsActive = true },
                new Tenant { Id = b, Slug = "dash-b", Name = "B", IsActive = true });
            await platform.SaveChangesAsync();

            int staying, departing, arriving, pendingArrival, overdueArrival, oldArrival, cancelled, groupFirst;
            int r1, r2, r3, r4;
            await using (var hotelA = new ApplicationDbContext(options, new TestTenant(a)))
            {
                var rooms = new[] { Room("101"), Room("102"), Room("103"), Room("104"), Room("105", active: false) };
                hotelA.Rooms.AddRange(rooms);
                await hotelA.SaveChangesAsync();
                (r1, r2, r3, r4) = (rooms[0].Id, rooms[1].Id, rooms[2].Id, rooms[3].Id);

                var stayingRes = Booking(r1, d.AddDays(-2), d.AddDays(1), ReservationStatus.CheckedIn, 3000, 500, "Konaklayan", children: 1);
                var departingRes = Booking(r2, d.AddDays(-2), d, ReservationStatus.CheckedIn, 2000, 2000, "Çıkan");
                var arrivingRes = Booking(r2, d, d.AddDays(2), ReservationStatus.Confirmed, 2000, 0, "Gelen");
                var pendingArrivalRes = Booking(r3, d, d.AddDays(1), ReservationStatus.Pending, 900, 0, "Bekleyen Gelen");
                var overdueRes = Booking(r3, d.AddDays(-3), d.AddDays(-1), ReservationStatus.Confirmed, 1500, 0, "Gelmedi Mi");
                var oldRes = Booking(r3, d.AddDays(-10), d.AddDays(-8), ReservationStatus.Confirmed, 1500, 0, "Çok Eski");
                var cancelledRes = Booking(r4, d.AddDays(-1), d.AddDays(2), ReservationStatus.Cancelled, 4000, 0, "İptal");
                var group1 = Booking(r1, d.AddDays(20), d.AddDays(22), ReservationStatus.Pending, 1000, 0, "Grup", externalId: "GRP-DASH");
                var group2 = Booking(r2, d.AddDays(20), d.AddDays(23), ReservationStatus.Pending, 1500, 0, "Grup", externalId: "GRP-DASH");
                hotelA.Reservations.AddRange(stayingRes, departingRes, arrivingRes, pendingArrivalRes, overdueRes, oldRes, cancelledRes, group1, group2);
                hotelA.BlockedDates.Add(new BlockedDate { RoomId = r4, StartDate = d.AddDays(-1), EndDate = d.AddDays(1) });
                var category = new ExpenseCategory { Name = "Genel" };
                hotelA.ExpenseCategories.Add(category);
                await hotelA.SaveChangesAsync();
                hotelA.Expenses.AddRange(
                    new Expense { Date = d, Amount = 250, Description = "Bugün", ExpenseCategoryId = category.Id },
                    new Expense { Date = d.AddDays(-1), Amount = 999, Description = "Dün", ExpenseCategoryId = category.Id });
                hotelA.PaymentEntries.AddRange(
                    Entry(stayingRes.Id, d, 700, PaymentEntryKind.Collection, PaymentMethods.Cash),
                    Entry(stayingRes.Id, d, -200, PaymentEntryKind.Refund, PaymentMethods.CreditCard),
                    Entry(departingRes.Id, d, 5000, PaymentEntryKind.Opening, PaymentMethods.Cash),
                    Entry(departingRes.Id, d.AddDays(-1), 300, PaymentEntryKind.Collection, PaymentMethods.Cash));
                await hotelA.SaveChangesAsync();
                // CreatedAt kayıtta UtcNow'a çekilir; "bugün alınmadı" senaryosu doğrudan SQL ile eskitilir.
                await hotelA.Reservations.Where(r => r.Id == oldRes.Id || r.Id == overdueRes.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.CreatedAt, DateTime.UtcNow.AddDays(-12)));

                (staying, departing, arriving, pendingArrival, overdueArrival, oldArrival, cancelled, groupFirst) =
                    (stayingRes.Id, departingRes.Id, arrivingRes.Id, pendingArrivalRes.Id, overdueRes.Id, oldRes.Id, cancelledRes.Id, group1.Id);
            }
            await using (var hotelB = new ApplicationDbContext(options, new TestTenant(b)))
            {
                var room = Room("B1");
                hotelB.Rooms.Add(room);
                var category = new ExpenseCategory { Name = "B" };
                hotelB.ExpenseCategories.Add(category);
                await hotelB.SaveChangesAsync();
                var other = Booking(room.Id, d.AddDays(-1), d.AddDays(1), ReservationStatus.CheckedIn, 9000, 0, "B Misafir");
                hotelB.Reservations.Add(other);
                hotelB.Expenses.Add(new Expense { Date = d, Amount = 7777, Description = "B", ExpenseCategoryId = category.Id });
                await hotelB.SaveChangesAsync();
                hotelB.PaymentEntries.Add(Entry(other.Id, d, 8888, PaymentEntryKind.Collection, PaymentMethods.Cash));
                await hotelB.SaveChangesAsync();
            }

            await using var readA = new ApplicationDbContext(options, new TestTenant(a));
            var dash = await new DashboardService(readA, tenant: new TestTenant(a)).GetDashboardDataAsync(d);

            // Doluluk: 4 aktif oda; bu gece 101 (konaklayan) ve 102 (bugün gelen onaylı) dolu. Bekleyen giriş odayı tutmaz.
            Assert.Equal((d, 4, 2, 50.0), (dash.Date, dash.TotalRooms, dash.OccupiedRooms, dash.OccupancyRate));
            Assert.Equal(2 + 1 + 2, dash.InHouseGuests);
            Assert.Equal(new[] { arriving, pendingArrival }.Order(), dash.Arrivals.Select(s => s.Id).Order());
            Assert.Equal(new[] { departing }, dash.Departures.Select(s => s.Id));
            // Günlük durum kartı: konaklayan = girişi bugünden önce, çıkışı sonra; bugün gelen/çıkan ayrı grupta.
            Assert.Equal(new[] { staying, arriving }.Order(), dash.InHouse.Select(s => s.Id).Order());
            Assert.Equal(new[] { ("101", DashboardRoomState.Occupied, (int?)staying), ("102", DashboardRoomState.Turnover, arriving),
                    ("103", DashboardRoomState.Free, null), ("104", DashboardRoomState.Blocked, null) },
                dash.Rooms.Select(r => (r.RoomCode, r.State, r.ReservationId)));

            // Onay işi: web grubu tek iş + bekleyen tekli giriş = 2; grup satırı iki odayı ve toplamı taşır.
            Assert.Equal(2, dash.PendingReservations);
            var groupRow = dash.PendingList.Single(s => s.RoomCount > 1);
            Assert.Equal((groupFirst, 2, "101, 102", true, 2500m), (groupRow.Id, groupRow.RoomCount, groupRow.RoomCode, groupRow.MixedDates, groupRow.TotalPrice));
            Assert.DoesNotContain(dash.RecentList, s => s.Id == cancelled);
            Assert.Single(dash.RecentList, s => s.RoomCount == 2);

            // "Geldi mi?": son 7 gün, Onaylı, giriş yapılmamış; 10 gün önceki ve bugün gelen sorulmaz.
            Assert.Equal(new[] { overdueArrival }, dash.ArrivalCheckList.Select(s => s.Id));
            Assert.DoesNotContain(dash.ArrivalCheckList, s => s.Id == oldArrival);

            // Para: bu gece gelir 1000 (3000/3) + 1000 (2000/2); tahsil edilecek 2500 + 0 + 2000; bugün alınan iptal hariç
            // ve eskitilen iki kayıt hariç 6 kayıt; gider yalnız bugünkü 250; kasa 700 − 200 (Önceki kayıt ve dün hariç).
            Assert.Equal((2000m, 4500m), (dash.TonightRevenue, dash.OpenBalance));
            Assert.Equal((6, 3000m + 2000m + 2000m + 900m + 1000m + 1500m), (dash.NewReservationCount, dash.NewReservationAmount));
            Assert.Equal(250m, dash.TodayExpenses);
            Assert.Equal(500m, dash.CashNet);
            Assert.Equal(new[] { ("Nakit", 700m), ("Kredi Kartı", -200m) }, dash.CashMethods.Select(m => (m.Name, m.Net)));
        }
        finally
        {
            await platform.Database.EnsureDeletedAsync();
        }
    }

    // Online ödeme testi B5: sağlayıcıda tahsil edilmiş ama işlenmemiş ödeme (iptal edilmiş rezervasyonda da) panoda
    // sayılır; başarılı/bekleyen/başarısız denemeler ve başka otelin kaydı sayılmaz.
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Payments_needing_a_decision_are_listed_within_the_tenant()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var d = DateTime.Today;
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            platform.Tenants.AddRange(new Tenant { Id = a, Slug = "pay-a", Name = "A", IsActive = true },
                new Tenant { Id = b, Slug = "pay-b", Name = "B", IsActive = true });
            await platform.SaveChangesAsync();

            int cancelledId, openId, partialId;
            await using (var hotelA = new ApplicationDbContext(options, new TestTenant(a)))
            {
                var room = Room("101");
                hotelA.Rooms.Add(room);
                await hotelA.SaveChangesAsync();
                var cancelledRes = Booking(room.Id, d.AddDays(5), d.AddDays(6), ReservationStatus.Cancelled, 3600, 0, "İptal Edilen");
                var openRes = Booking(room.Id, d.AddDays(8), d.AddDays(9), ReservationStatus.Confirmed, 5600, 5600, "Açık");
                // B4: ön ödemenin altında kısmi ödeme alınmış, onay bekleyen rezervasyon.
                var partialRes = Booking(room.Id, d.AddDays(10), d.AddDays(12), ReservationStatus.Pending, 7200, 500.50m, "Kısmi");
                partialRes.PrepaymentAmount = 3600;
                hotelA.Reservations.AddRange(cancelledRes, openRes, partialRes);
                await hotelA.SaveChangesAsync();
                (cancelledId, openId, partialId) = (cancelledRes.Id, openRes.Id, partialRes.Id);
                hotelA.Payments.AddRange(
                    Pay(cancelledId, 3600, "ReviewRequired"),
                    Pay(cancelledId, 3600, "Pending"),
                    Pay(openId, 5600, "Success"),
                    Pay(openId, 200, "RefundUnknown"),
                    Pay(openId, 100, "Failed"));
                await hotelA.SaveChangesAsync();
            }
            await using (var hotelB = new ApplicationDbContext(options, new TestTenant(b)))
            {
                var room = Room("B1");
                hotelB.Rooms.Add(room);
                await hotelB.SaveChangesAsync();
                var other = Booking(room.Id, d.AddDays(1), d.AddDays(2), ReservationStatus.Cancelled, 900, 0, "B Misafir");
                hotelB.Reservations.Add(other);
                await hotelB.SaveChangesAsync();
                hotelB.Payments.Add(Pay(other.Id, 900, "ReviewRequired"));
                await hotelB.SaveChangesAsync();
            }

            await using var readA = new ApplicationDbContext(options, new TestTenant(a));
            var dash = await new DashboardService(readA, tenant: new TestTenant(a)).GetDashboardDataAsync(d);

            Assert.Equal(2, dash.PaymentAttentionCount);
            Assert.Equal(new[] { (cancelledId, "İptal Edilen", 3600m, "ReviewRequired"), (openId, "Açık", 200m, "RefundUnknown") }.Order(),
                dash.PaymentAttention.Select(p => (p.ReservationId, p.GuestName, p.Amount, p.Status)).Order());
            Assert.Equal(3099.50m, dash.PendingList.Single(s => s.Id == partialId).DepositShortfall);
        }
        finally
        {
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private static Payment Pay(int reservationId, decimal amount, string status) => new()
    {
        ReservationId = reservationId, Provider = "Iyzico", ConversationId = Guid.NewGuid().ToString("N"),
        Amount = amount, Currency = "TRY", Status = status
    };

    private static Room Room(string code, bool active = true) =>
        new() { Name = "Oda " + code, RoomCode = code, Capacity = 4, BasePrice = 1000, IsActive = active };

    private static Reservation Booking(int roomId, DateTime checkIn, DateTime checkOut, ReservationStatus status,
        decimal total, decimal paid, string name, int children = 0, string? externalId = null) => new()
    {
        RoomId = roomId, CheckInDate = checkIn, CheckOutDate = checkOut, GuestName = name, GuestCount = 2, ChildCount = children,
        Status = status, Currency = "TL", TotalPrice = total, PaidAmount = paid, PaymentMethod = PaymentMethods.Cash, ExternalId = externalId
    };

    private static PaymentEntry Entry(int reservationId, DateTime date, decimal amount, PaymentEntryKind kind, string method) =>
        new() { ReservationId = reservationId, Date = date, Amount = amount, Kind = kind, Method = method, CreatedBy = "test" };

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}
