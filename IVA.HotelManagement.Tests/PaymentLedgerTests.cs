using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Heritage tahsilat defteri. Korunan kurallar:
//   • Reservation.PaidAmount yalnız defter satırlarıyla değişir; toplam her zaman satırların toplamıdır.
//   • Tahsilat kalanı aşamaz, ileri tarihli ve iptal edilmiş rezervasyona girilemez. Satır silinmez, "geri al" eksi satırdır;
//     bir satır bir kez geri alınır, online ödeme satırı elle geri alınamaz.
//   • Panel düzenlemesi ödenen tutarı yazmaz; toplam alınmış ödemenin altına düşürülemez; "Ödendi" kalan için satır yazar.
//   • Tahsilat kaydı olan rezervasyon silinmez. Migration önceki ödenen tutarı tek "Önceki kayıt" satırına taşır.
public sealed class PaymentLedgerTests
{
    [Fact]
    public async Task Collect_writes_entries_and_keeps_paid_amount_equal_to_their_sum()
    {
        await using var db = Db();
        var id = await BookingAsync(db, total: 2000);
        var ledger = new PaymentLedgerService(db);

        Assert.True((await ledger.CollectAsync(id, 500, PaymentMethods.Cash, DateTime.Today.AddDays(-1), " kapora ", "Ayşe")).Success);
        Assert.True((await ledger.CollectAsync(id, 1500, PaymentMethods.BankTransfer, null, null, "Ayşe")).Success);

        var reservation = await db.Reservations.AsNoTracking().SingleAsync(r => r.Id == id);
        var entries = await db.PaymentEntries.AsNoTracking().Where(e => e.ReservationId == id).ToListAsync();
        Assert.Equal(2000m, reservation.PaidAmount);
        Assert.Equal(reservation.PaidAmount, entries.Sum(e => e.Amount));
        var first = entries.Single(e => e.Amount == 500);
        Assert.Equal((PaymentEntryKind.Collection, PaymentMethods.Cash, "kapora", "Ayşe", DateTime.Today.AddDays(-1)),
            (first.Kind, first.Method, first.Note, first.CreatedBy, first.Date));

        var dto = (await ledger.GetAsync(id))!;
        Assert.Equal(0m, dto.Remaining);
        Assert.False(dto.CanCollect);
        Assert.All(dto.Entries, e => Assert.True(e.CanReverse));
    }

    [Fact]
    public async Task Collect_rejects_overpayment_future_dates_zero_and_cancelled_bookings()
    {
        await using var db = Db();
        var id = await BookingAsync(db, total: 1000);
        var ledger = new PaymentLedgerService(db);

        Assert.StartsWith("Tutar kalan bakiyeyi",
            (await ledger.CollectAsync(id, 1000.01m, PaymentMethods.Cash, null, null, "x")).Error);
        Assert.False((await ledger.CollectAsync(id, 0, PaymentMethods.Cash, null, null, "x")).Success);
        Assert.Equal("İleri bir tarih seçilemez.",
            (await ledger.CollectAsync(id, 100, PaymentMethods.Cash, DateTime.Today.AddDays(1), null, "x")).Error);
        Assert.False((await ledger.CollectAsync(id, 100, "Bilinmeyen", null, null, "x")).Success);

        var cancelled = await BookingAsync(db, total: 1000, status: ReservationStatus.Cancelled);
        Assert.Equal("İptal edilmiş rezervasyona tahsilat girilemez.",
            (await ledger.CollectAsync(cancelled, 100, PaymentMethods.Cash, null, null, "x")).Error);
        Assert.Equal(0, await db.PaymentEntries.CountAsync());
    }

    [Fact]
    public async Task Reverse_writes_a_negative_row_once_and_never_for_online_rows()
    {
        await using var db = Db();
        var id = await BookingAsync(db, total: 2000);
        var ledger = new PaymentLedgerService(db);
        Assert.True((await ledger.CollectAsync(id, 800, PaymentMethods.Cash, null, null, "Ayşe")).Success);
        var entryId = (await db.PaymentEntries.SingleAsync()).Id;

        var (ok, error, reservationId) = await ledger.ReverseAsync(entryId, "Mehmet");
        Assert.True(ok, error);
        Assert.Equal(id, reservationId);
        Assert.Equal("Bu tahsilat zaten geri alınmış.", (await ledger.ReverseAsync(entryId, "Mehmet")).Error);

        var rows = await db.PaymentEntries.AsNoTracking().OrderBy(e => e.Id).ToListAsync();
        Assert.Equal(new[] { 800m, -800m }, rows.Select(e => e.Amount));
        Assert.Equal((PaymentEntryKind.Reversal, entryId, "Mehmet"), (rows[1].Kind, rows[1].ReversesEntryId, rows[1].CreatedBy));
        Assert.Equal(0m, (await db.Reservations.AsNoTracking().SingleAsync()).PaidAmount);
        var dto = (await ledger.GetAsync(id))!;
        Assert.True(dto.Entries.Single(e => e.Id == entryId).IsReversed);
        Assert.All(dto.Entries, e => Assert.False(e.CanReverse));

        // Online ödemeye bağlı satır elle geri alınamaz (iade sağlayıcı üzerinden yapılır).
        var reservation = await db.Reservations.SingleAsync();
        var payment = new Payment { ReservationId = id, Provider = "Iyzico", ConversationId = "c1", Amount = 500, Status = "Success" };
        db.Payments.Add(payment);
        await db.SaveChangesAsync();
        PaymentLedger.Record(db, reservation, 500, PaymentEntryKind.Collection, PaymentMethods.CreditCard, PaymentLedger.OnlineActor, payment.Id);
        await db.SaveChangesAsync();
        var online = await db.PaymentEntries.SingleAsync(e => e.PaymentId == payment.Id);
        Assert.StartsWith("Online ödeme geri alınamaz", (await ledger.ReverseAsync(online.Id, "Mehmet")).Error);
        Assert.Equal(500m, (await db.Reservations.AsNoTracking().SingleAsync()).PaidAmount);
    }

    [Fact]
    public async Task Panel_edit_ignores_paid_amount_and_mark_as_paid_records_the_remainder()
    {
        await using var db = Db();
        var id = await BookingAsync(db, total: 2000, method: PaymentMethods.BankTransfer);
        var service = Website(db);
        Assert.True((await new PaymentLedgerService(db).CollectAsync(id, 500, PaymentMethods.Cash, null, null, "Ayşe")).Success);

        var edit = (await service.GetForEditAsync(id))!;
        edit.PaidAmount = 1999;      // eski form alanı: artık yok sayılır
        edit.Notes = "Not";
        Assert.True((await service.UpdateReservationAsync(edit)).Success);
        Assert.Equal(500m, (await db.Reservations.AsNoTracking().SingleAsync()).PaidAmount);

        edit = (await service.GetForEditAsync(id))!;
        edit.TotalPrice = 400;       // alınmış 500'ün altına düşürülemez
        Assert.StartsWith("Toplam tutar alınan ödemenin", (await service.UpdateReservationAsync(edit)).Error);

        Assert.True((await service.MarkAsPaidAsync(id, "Mehmet")).Success);
        var rows = await db.PaymentEntries.AsNoTracking().OrderBy(e => e.Id).ToListAsync();
        Assert.Equal(2000m, (await db.Reservations.AsNoTracking().SingleAsync()).PaidAmount);
        Assert.Equal((1500m, PaymentMethods.BankTransfer, "Mehmet"), (rows[^1].Amount, rows[^1].Method, rows[^1].CreatedBy));
        Assert.False((await service.MarkAsPaidAsync(id, "Mehmet")).Success);
    }

    [Fact]
    public async Task Reservation_with_ledger_rows_cannot_be_deleted()
    {
        await using var db = Db();
        var id = await BookingAsync(db, total: 1000, status: ReservationStatus.Cancelled);
        var reservation = await db.Reservations.SingleAsync();
        PaymentLedger.Record(db, reservation, 100, PaymentEntryKind.Collection, PaymentMethods.Cash, "Ayşe");
        PaymentLedger.Record(db, reservation, -100, PaymentEntryKind.Reversal, PaymentMethods.Cash, "Ayşe");
        await db.SaveChangesAsync();

        var (ok, error) = await Website(db).DeleteAsync(id);
        Assert.False(ok);
        Assert.StartsWith("Bu rezervasyonda tahsilat kaydı var.", error);
        Assert.Equal(1, await db.Reservations.CountAsync());
    }

    // ===== PostgreSQL: migration açılış satırları ve iki otel =====

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Migration_moves_existing_paid_amounts_into_opening_rows_per_tenant()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.GetService<IMigrator>().MigrateAsync("AddTenantTaxRates");
            // Eski kayıtlar güncel modelle yazılıyor: sonraki migration'ların eklediği rezervasyon sütunları geçici açılır,
            // tam migration'dan önce kaldırılır (migration onları kendisi ekler).
            await platform.Database.ExecuteSqlRawAsync("ALTER TABLE \"Reservations\" ADD \"TermsAcceptedAt\" timestamp NULL, " +
                "ADD \"TermsVersion\" varchar(40) NULL, ADD \"TermsLanguage\" varchar(5) NULL, " +
                "ADD \"CancellationRequestedAt\" timestamp NULL, ADD \"CancellationRequestMessage\" varchar(500) NULL, " +
                "ADD \"IdentityDocumentType\" integer NULL, ADD \"InvoiceIssued\" boolean NOT NULL DEFAULT false, ADD \"BoardType\" integer NULL");
            // Güncel SaveChanges, rezervasyon geçmişini de yazar; bu tarihsel migration testinde
            // tablo geçici kurulur ve gerçek AddTenantReservationChanges migration'ından önce kaldırılır.
            await platform.Database.ExecuteSqlRawAsync("CREATE TABLE \"ReservationChanges\" (" +
                "\"Id\" integer GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, " +
                "\"ReservationId\" integer NOT NULL, \"TenantId\" uuid NOT NULL, " +
                "\"Field\" varchar(30) NOT NULL, \"OldValue\" varchar(500), " +
                "\"NewValue\" varchar(500), \"Actor\" varchar(100), " +
                "\"CreatedAt\" timestamp NOT NULL, \"UpdatedAt\" timestamp NULL)");
            await LegacyTenantRows.InsertAsync(platform, a, "ledger-a", "A", isActive: true);
            await LegacyTenantRows.InsertAsync(platform, b, "ledger-b", "B", isActive: true);
            await using (var hotelA = new ApplicationDbContext(options, new TestTenant(a)))
            {
                var room = await RoomAsync(hotelA);
                hotelA.Reservations.AddRange(
                    Existing(room, 1, 750.50m, PaymentMethods.Cash),
                    Existing(room, 5, 0m, PaymentMethods.Cash));
                await hotelA.SaveChangesAsync();
            }
            await using (var hotelB = new ApplicationDbContext(options, new TestTenant(b)))
            {
                var room = await RoomAsync(hotelB);
                hotelB.Reservations.Add(Existing(room, 1, 300m, PaymentMethods.BankTransfer));
                await hotelB.SaveChangesAsync();
            }

            await platform.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "Reservations"
                DROP COLUMN "TermsAcceptedAt", DROP COLUMN "TermsVersion", DROP COLUMN "TermsLanguage",
                DROP COLUMN "CancellationRequestedAt", DROP COLUMN "CancellationRequestMessage",
                DROP COLUMN "IdentityDocumentType", DROP COLUMN "InvoiceIssued", DROP COLUMN "BoardType"
                """);
            await platform.Database.ExecuteSqlRawAsync("DROP TABLE \"ReservationChanges\"");
            await platform.Database.MigrateAsync();

            await using var readA = new ApplicationDbContext(options, new TestTenant(a));
            var rowA = await readA.PaymentEntries.AsNoTracking().SingleAsync();
            Assert.Equal((750.50m, PaymentEntryKind.Opening, PaymentMethods.Cash, "Sistem"), (rowA.Amount, rowA.Kind, rowA.Method, rowA.CreatedBy));
            Assert.Equal(a, rowA.TenantId);
            await using var readB = new ApplicationDbContext(options, new TestTenant(b));
            var rowB = await readB.PaymentEntries.AsNoTracking().SingleAsync();
            Assert.Equal((300m, PaymentMethods.BankTransfer, b), (rowB.Amount, rowB.Method, rowB.TenantId));

            // B oteli A'nın satırını geri alamaz (tenant filtresi).
            Assert.Equal("Tahsilat kaydı bulunamadı.", (await new PaymentLedgerService(readB).ReverseAsync(rowA.Id, "x")).Error);
            // Önceki kayıt geri alınabilir.
            var (ok, error, _) = await new PaymentLedgerService(readA).ReverseAsync(rowA.Id, "Ayşe");
            Assert.True(ok, error);
            Assert.Equal(0m, (await readA.Reservations.AsNoTracking().SingleAsync(r => r.Id == rowA.ReservationId)).PaidAmount);
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException("Invalid test database target.");
            Npgsql.NpgsqlConnection.ClearAllPools();
            await platform.Database.EnsureDeletedAsync();
        }
    }

    // ===== YARDIMCILAR =====

    private static ApplicationDbContext Db() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning)).Options,
        SingleTenantCompatibility.CreateContext());

    private static async Task<int> RoomAsync(ApplicationDbContext db)
    {
        var room = new Room { Name = "Oda", RoomCode = Guid.NewGuid().ToString("N")[..8], Capacity = 4, BasePrice = 1000, IsActive = true };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        return room.Id;
    }

    private static async Task<int> BookingAsync(ApplicationDbContext db, decimal total,
        ReservationStatus status = ReservationStatus.Confirmed, string method = PaymentMethods.Cash)
    {
        var room = await RoomAsync(db);
        var reservation = Existing(room, 10, 0m, method);
        reservation.TotalPrice = total;
        reservation.Status = status;
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();
        return reservation.Id;
    }

    private static Reservation Existing(int roomId, int offset, decimal paid, string method) => new()
    {
        RoomId = roomId, CheckInDate = DateTime.Today.AddDays(offset), CheckOutDate = DateTime.Today.AddDays(offset + 2),
        GuestName = "Misafir", GuestCount = 2, Status = ReservationStatus.Confirmed, Currency = "TL",
        TotalPrice = 2000, PaidAmount = paid, PaymentMethod = method
    };

    private static ReservationService Website(ApplicationDbContext db)
    {
        var rooms = new RoomRepository(db);
        var cache = new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), SingleTenantCompatibility.CreateContext());
        return new ReservationService(new ReservationRepository(db), rooms, new RoomPricingService(new RoomPricingRepository(db), rooms),
            new BlockedDateService(db, cache), new KeyTranslator(), new ExtraServiceService(db), cache, db);
    }

    private sealed class KeyTranslator : ITranslator
    {
        public string this[string key] => key;
        public string Lang => "tr";
        public bool IsRtl => false;
        public string NativeName => "tr";
        public string FlagIcon => "";
        public string Url(string path) => path;
    }

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}
