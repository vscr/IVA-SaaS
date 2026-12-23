using ClosedXML.Excel;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Heritage CashReportTests (Faz 6.2) servis düzeyinde + SaaS eki: kasa tahsilat defterini okur. "Önceki kayıt" ve onun geri
// alınması kasaya sayılmaz; normal geri alma ve iade eksi; online kart ayrı satır; gider ayrı düşülür; otel ayrımı.
public sealed class CashReportTests
{
    [Fact]
    public void Aralik_cevrilir_saat_atilir_ve_en_fazla_366_gun()
    {
        var (from, to) = CashReportService.Normalize(new DateTime(2026, 10, 9, 15, 0, 0), new DateTime(2026, 10, 1, 8, 0, 0));
        Assert.Equal((new DateTime(2026, 10, 1), new DateTime(2026, 10, 9)), (from, to));
        var (start, end) = CashReportService.Normalize(new DateTime(2025, 1, 1), new DateTime(2027, 1, 1));
        Assert.Equal(ICashReportService.MaxDays - 1, (end - start).Days);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Kasa_defteri_kurallarla_ve_otel_icinde_toplar()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var d = new DateTime(2026, 10, 9);
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            platform.Tenants.AddRange(new Tenant { Id = a, Slug = "cash-a", Name = "A", IsActive = true },
                new Tenant { Id = b, Slug = "cash-b", Name = "B", IsActive = true });
            await platform.SaveChangesAsync();

            int reservationId;
            await using (var hotelA = new ApplicationDbContext(options, new TestTenant(a)))
            {
                var room = new Room { Name = "Oda", RoomCode = "101", Capacity = 2, BasePrice = 1000, IsActive = true };
                hotelA.Rooms.Add(room);
                await hotelA.SaveChangesAsync();
                var res = Booking(room.Id, d, "Ayşe");
                hotelA.Reservations.Add(res);
                var category = new ExpenseCategory { Name = "Temizlik" };
                hotelA.ExpenseCategories.Add(category);
                await hotelA.SaveChangesAsync();
                reservationId = res.Id;

                var payment = new Payment { ReservationId = res.Id, Provider = "Iyzico", ConversationId = "c1", Amount = 900, Status = "Success" };
                hotelA.Payments.Add(payment);
                var opening = Entry(res.Id, d, 5000, PaymentEntryKind.Opening, PaymentMethods.Cash);
                var collected = Entry(res.Id, d, 1000, PaymentEntryKind.Collection, PaymentMethods.Cash);
                hotelA.PaymentEntries.AddRange(opening, collected);
                await hotelA.SaveChangesAsync();
                hotelA.PaymentEntries.AddRange(
                    Entry(res.Id, d, -5000, PaymentEntryKind.Reversal, PaymentMethods.Cash, reverses: opening.Id),   // düzeltme: sayılmaz
                    Entry(res.Id, d, -400, PaymentEntryKind.Reversal, PaymentMethods.Cash, reverses: collected.Id),  // kasadan çıkış
                    Entry(res.Id, d, 900, PaymentEntryKind.Collection, PaymentMethods.CreditCard, paymentId: payment.Id),
                    Entry(res.Id, d, -300, PaymentEntryKind.Refund, PaymentMethods.CreditCard, paymentId: payment.Id),
                    Entry(res.Id, d, 200, PaymentEntryKind.Collection, PaymentMethods.BankTransfer),
                    Entry(res.Id, d.AddDays(-1), 777, PaymentEntryKind.Collection, PaymentMethods.Cash));            // başka gün
                hotelA.Expenses.AddRange(
                    new Expense { Date = d, Amount = 150, Description = "Deterjan", ExpenseCategoryId = category.Id },
                    new Expense { Date = d.AddDays(-1), Amount = 999, Description = "Dün", ExpenseCategoryId = category.Id });
                await hotelA.SaveChangesAsync();
                await hotelA.PaymentEntries.ExecuteUpdateAsync(s => s.SetProperty(e => e.CreatedAt,
                    new DateTime(2026, 10, 8, 22, 30, 0, DateTimeKind.Utc)));
            }
            await using (var hotelB = new ApplicationDbContext(options, new TestTenant(b)))
            {
                var room = new Room { Name = "Oda", RoomCode = "B1", Capacity = 2, BasePrice = 1000, IsActive = true };
                hotelB.Rooms.Add(room);
                await hotelB.SaveChangesAsync();
                var res = Booking(room.Id, d, "Başka");
                hotelB.Reservations.Add(res);
                await hotelB.SaveChangesAsync();
                hotelB.PaymentEntries.Add(Entry(res.Id, d, 8888, PaymentEntryKind.Collection, PaymentMethods.Cash));
                await hotelB.SaveChangesAsync();
            }

            await using var db = new ApplicationDbContext(options, new TestTenant(a));
            var cash = new CashReportService(db);
            var day = await cash.GetAsync(d, d);
            Assert.True(day.IsSingleDay);
            Assert.Equal(new[] { ("Nakit", 1000m, -400m), ("Banka Havalesi", 200m, 0m), ("Kredi Kartı (online)", 900m, -300m) },
                day.Methods.Select(m => (m.Name, m.In, m.Out)));
            Assert.Equal(1400m, day.Net);
            Assert.Equal((150m, 1), (day.Expenses, day.ExpenseCount));
            Assert.Equal(1250m, day.NetAfterExpenses);
            Assert.Equal(5, day.Entries.Count);                      // önceki kayıt ve onun geri alınması yok
            Assert.All(day.Entries, e => Assert.Equal(reservationId, e.ReservationId));
            Assert.Contains(day.Entries, e => e.KindName == "Geri alma" && e.Amount == -400m);
            Assert.All(day.Entries, e => Assert.Equal(new DateTime(2026, 10, 9, 1, 30, 0), e.EnteredAt));
            var utcCash = new CashReportService(db, tenant: new TestTenant(a, "UTC"));
            Assert.All((await utcCash.GetAsync(d, d)).Entries,
                e => Assert.Equal(new DateTime(2026, 10, 8, 22, 30, 0), e.EnteredAt));
            Assert.DoesNotContain(day.Entries, e => e.Amount == 8888m);

            var range = await cash.GetAsync(d, d.AddDays(-1));       // ters aralık çevrilir
            Assert.False(range.IsSingleDay);
            Assert.Equal(2177m, range.Net);
            Assert.Equal(1149m, range.Expenses);

            var summaryOnly = await cash.GetAsync(d, d, includeEntries: false);
            Assert.Empty(summaryOnly.Entries);
            Assert.Equal(1400m, summaryOnly.Net);

            // Bugün kutusu aynı hesabı kullanır.
            var today = await new DashboardService(db).GetDashboardDataAsync(d);
            Assert.Equal(1400m, today.CashNet);
            Assert.Equal(new[] { "Nakit", "Banka Havalesi", "Kredi Kartı (online)" }, today.CashMethods.Select(m => m.Name));

            using var workbook = new XLWorkbook(new MemoryStream(await cash.ExportToExcelAsync(d, d)));
            Assert.Equal(new[] { "Özet", "Hareketler", "Giderler" }, workbook.Worksheets.Select(w => w.Name));
            Assert.Equal("Temizlik", workbook.Worksheet("Giderler").Cell(2, 3).GetString());
            Assert.Equal(6, workbook.Worksheet("Hareketler").LastRowUsed()!.RowNumber());   // başlık + 5 satır
        }
        finally
        {
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private static Reservation Booking(int roomId, DateTime checkIn, string name) => new()
    {
        RoomId = roomId, CheckInDate = checkIn, CheckOutDate = checkIn.AddDays(2), GuestName = name, GuestCount = 2,
        Status = ReservationStatus.Confirmed, Currency = "TL", TotalPrice = 3000, PaymentMethod = PaymentMethods.Cash
    };

    private static PaymentEntry Entry(int reservationId, DateTime date, decimal amount, PaymentEntryKind kind, string method,
        int? reverses = null, int? paymentId = null) =>
        new()
        {
            ReservationId = reservationId, Date = date, Amount = amount, Kind = kind, Method = method, CreatedBy = "test",
            ReversesEntryId = reverses, PaymentId = paymentId
        };

    private sealed record TestTenant(Guid Id, string TimeZoneId = "Europe/Istanbul") : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test", TimeZoneId);
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}
