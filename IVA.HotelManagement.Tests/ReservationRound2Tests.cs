using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Second round: status transitions decided on the locked current row (H-3), stale writes refused (H-5) and room
// blocks honoured on reactivation (H-6). PostgreSQL tests use their own disposable database.
public sealed class ReservationRound2Tests
{
    [Fact]
    public async Task InvoiceFlagIsReservationScopedAndReportExcludesCancelledBookings()
    {
        await using var db = Db(Memory());
        var roomId = await RoomAsync(db);
        var first = await BookingAsync(db, roomId, ReservationStatus.Confirmed);
        var second = await BookingAsync(db, roomId, ReservationStatus.Confirmed);
        var cancelled = await BookingAsync(db, roomId, ReservationStatus.Cancelled);
        var service = Website(db);

        Assert.True((await service.SetInvoiceIssuedAsync(first, true)).Success);
        Assert.True((await service.SetInvoiceIssuedAsync(cancelled, true)).Success);
        Assert.True((await service.GetConfirmationAsync(first))!.InvoiceIssued);
        Assert.False((await service.GetConfirmationAsync(second))!.InvoiceIssued);

        // Bookings start 10 days from today (BookingAsync default); late in December that is next year.
        var stayYear = DateTime.Today.AddDays(10).Year;
        var report = await new ReportService(db, new SiteSettingService(db)).GetReportAsync(stayYear, roomId);
        Assert.Equal(1, report.YearlyInvoicedCount);
        Assert.Equal(2000m, report.YearlyInvoicedAmount);

        Assert.True((await service.SetInvoiceIssuedAsync(first, false)).Success);
        Assert.False((await service.GetConfirmationAsync(first))!.InvoiceIssued);
        Assert.False((await service.SetInvoiceIssuedAsync(int.MaxValue, true)).Success);
    }

    private const string ChangedMeanwhile =
        "Rezervasyon bu sırada başka bir işlemle değişti (ör. oda/tarih taşındı veya durumu güncellendi). " +
        "Sayfayı yenileyip tekrar deneyin; eski bilgiler üzerine yazılmadı.";
    private const string AgencyChanged =
        "Rezervasyon bu sırada değişti (ör. otel tarafından taşındı, iptal edildi veya giriş yapıldı). Sayfayı yenileyip tekrar deneyin.";
    private const string FrontDeskDenied =
        "Bu durum değişikliği için yetkiniz yok; personel yalnız onaylı rezervasyonda giriş, " +
        "onaylı veya girişi yapılmış rezervasyonda çıkış yapabilir.";
    private const string BlockedReactivation =
        "Bu tarihlerde oda kapalı (bloke); iptal edilen rezervasyon durum değişikliğiyle yeniden etkinleştirilemez. " +
        "Blokajı kaldırın ya da yönetici olarak rezervasyonu düzenleme ekranından bilinçli şekilde kaydedin.";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    // ---------- AT2-H3-1 Staff (front desk) transition matrix ----------
    public static IEnumerable<object[]> Pairs() =>
        from source in Enum.GetValues<ReservationStatus>()
        from target in Enum.GetValues<ReservationStatus>()
        select new object[] { source, target };

    private static readonly HashSet<(ReservationStatus, ReservationStatus)> FrontDeskAllowed =
    [
        (ReservationStatus.Confirmed, ReservationStatus.CheckedIn),
        (ReservationStatus.Confirmed, ReservationStatus.CheckedOut),
        (ReservationStatus.CheckedIn, ReservationStatus.CheckedOut)
    ];

    [Theory]
    [MemberData(nameof(Pairs))]
    public async Task FrontDeskMatrixInMemory(ReservationStatus from, ReservationStatus to)
    {
        await using var db = Db(Memory());
        var roomId = await RoomAsync(db);
        await FrontDeskMatrixAsync(db, roomId, from, to);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public Task FrontDeskMatrixPostgreSql() => WithDatabaseAsync(async options =>
    {
        foreach (var pair in Pairs())
        {
            await using var db = Db(options);
            var roomId = await RoomAsync(db);
            await FrontDeskMatrixAsync(db, roomId, (ReservationStatus)pair[0], (ReservationStatus)pair[1]);
        }
    });

    private static async Task FrontDeskMatrixAsync(ApplicationDbContext db, int roomId, ReservationStatus from, ReservationStatus to)
    {
        var id = await BookingAsync(db, roomId, from, 0);
        db.ChangeTracker.Clear();

        var result = await Website(db).UpdateStatusAsync(id, to, ReservationStatusActor.FrontDesk);

        db.ChangeTracker.Clear();
        var status = (await db.Reservations.AsNoTracking().SingleAsync(r => r.Id == id)).Status;
        var label = $"{from}->{to}";
        if (from == to)
        {
            Assert.True(result.Success, label);                        // same status is a successful no-op
            Assert.Equal(from, status);
        }
        else if (from == ReservationStatus.CheckedOut)
        {
            Assert.False(result.Success, label);
            Assert.Equal("Çıkış yapıldı statüsündeki rezervasyonların durumu değiştirilemez.", result.Error);
            Assert.Equal(from, status);
        }
        else if (FrontDeskAllowed.Contains((from, to)))
        {
            Assert.True(result.Success, $"{label}: {result.Error}");
            Assert.Equal(to, status);
        }
        else
        {
            Assert.False(result.Success, label);
            Assert.Equal(FrontDeskDenied, result.Error);
            Assert.Equal(from, status);
        }
    }

    [Fact]
    public async Task ManagementReopensACancelledBookingOnlyWhenTheRoomIsFree()
    {
        await using var db = Db(Memory());
        var roomId = await RoomAsync(db);
        var cancelled = await BookingAsync(db, roomId, ReservationStatus.Cancelled, 40);
        Assert.True((await Website(db).UpdateStatusAsync(cancelled, ReservationStatus.Confirmed, ReservationStatusActor.Management)).Success);
        var again = await BookingAsync(db, roomId, ReservationStatus.Cancelled, 40); // same nights, room now taken
        var refused = await Website(db).UpdateStatusAsync(again, ReservationStatus.Confirmed, ReservationStatusActor.Management);
        Assert.False(refused.Success);
        Assert.Equal("Bu tarihlerde oda başka bir rezervasyonla dolu; iptal edilen rezervasyon yeniden etkinleştirilemez.", refused.Error);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public Task NoShowReleasesNightsRetainsCollectedMoneyAndCannotReopenIntoConflict() => WithDatabaseAsync(async options =>
    {
        await using var db = Db(options);
        var roomId = await RoomAsync(db);
        var original = Existing(roomId, DateTime.Today, ReservationStatus.Confirmed);
        original.PaidAmount = 300;
        db.Reservations.Add(original);
        await db.SaveChangesAsync();
        var service = Website(db);
        Assert.True(await new ReservationRepository(db).HasConflictAsync(roomId, original.CheckInDate, original.CheckOutDate));

        var marked = await service.UpdateStatusAsync(original.Id, ReservationStatus.NoShow);
        Assert.True(marked.Success, marked.Error);
        Assert.False(await new ReservationRepository(db).HasConflictAsync(roomId, original.CheckInDate, original.CheckOutDate));
        Assert.Equal(300m, (await db.Reservations.SingleAsync(r => r.Id == original.Id)).PaidAmount);
        Assert.False((await service.UpdateStatusAsync(original.Id, ReservationStatus.CheckedOut)).Success);

        var replacement = Existing(roomId, DateTime.Today, ReservationStatus.Confirmed);
        db.Reservations.Add(replacement);
        await db.SaveChangesAsync();
        var reopen = await service.UpdateStatusAsync(original.Id, ReservationStatus.Confirmed);
        Assert.False(reopen.Success);
        Assert.Contains("Gelmedi geri alınamaz", reopen.Error);

        var report = await new ReportService(db, new SiteSettingService(db)).GetReportAsync(DateTime.Today.Year, roomId);
        Assert.Equal((1, 1, 300m, 2300m),
            (report.YearlyReservationCount, report.YearlyNoShowCount, report.YearlyNoShowAmount, report.YearlyRevenue));

        var future = await BookingAsync(db, roomId, ReservationStatus.Confirmed, 10);
        Assert.False((await service.UpdateStatusAsync(future, ReservationStatus.NoShow)).Success);
    });

    // ---------- AT2-H6-1 room block on reactivation ----------
    [Fact]
    public async Task BlockedNightsStopReactivationButNotTheExplicitAdminEdit()
    {
        await using var db = Db(Memory());
        var roomId = await RoomAsync(db);
        var id = await BookingAsync(db, roomId, ReservationStatus.Cancelled, 50);
        var checkIn = DateTime.Today.AddDays(50);
        var blocks = new BlockedDateService(db, Cache());
        await blocks.AddAsync(roomId, checkIn.AddDays(1), checkIn.AddDays(2));

        var refused = await Website(db).UpdateStatusAsync(id, ReservationStatus.Confirmed);
        Assert.False(refused.Success);
        Assert.Equal(BlockedReactivation, refused.Error);
        db.ChangeTracker.Clear();
        Assert.Equal(ReservationStatus.Cancelled, (await db.Reservations.SingleAsync(r => r.Id == id)).Status);

        // Front desk can never reopen it either, block or not.
        Assert.Equal(FrontDeskDenied, (await Website(db).UpdateStatusAsync(id, ReservationStatus.CheckedIn, ReservationStatusActor.FrontDesk)).Error);

        // The explicit admin edit is the deliberate override.
        var edit = (await Website(db).GetForEditAsync(id))!;
        edit.Status = ReservationStatus.Confirmed;
        edit.IsAdminOverride = true;
        var overridden = await Website(db).UpdateReservationAsync(edit);
        Assert.True(overridden.Success, overridden.Error);
        db.ChangeTracker.Clear();
        Assert.Equal(ReservationStatus.Confirmed, (await db.Reservations.SingleAsync(r => r.Id == id)).Status);

        // Once the block is gone a plain status reactivation works.
        var second = await BookingAsync(db, roomId, ReservationStatus.Cancelled, 70);
        await blocks.AddAsync(roomId, DateTime.Today.AddDays(70), DateTime.Today.AddDays(71));
        Assert.False((await Website(db).UpdateStatusAsync(second, ReservationStatus.Confirmed)).Success);
        foreach (var block in await db.BlockedDates.Where(b => b.RoomId == roomId && b.StartDate >= DateTime.Today.AddDays(70)).ToListAsync())
            await blocks.DeleteAsync(block.Id);
        db.ChangeTracker.Clear();
        var accepted = await Website(db).UpdateStatusAsync(second, ReservationStatus.Confirmed);
        Assert.True(accepted.Success, accepted.Error);
    }

    // ---------- AT2-H5-3 stale edit form ----------
    [Fact]
    public async Task LegacyChildCountCanBeEditedUnchangedButNewCountRequiresAges()
    {
        await using var db = Db(Memory());
        var roomId = await RoomAsync(db);
        var room = await db.Rooms.SingleAsync(r => r.Id == roomId);
        room.MaxChildren = 2;
        var id = await BookingAsync(db, roomId, ReservationStatus.Confirmed, 90);
        var reservation = await db.Reservations.SingleAsync(r => r.Id == id);
        reservation.ChildCount = 2;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var edit = (await Website(db).GetForEditAsync(id))!;
        edit.Notes = "Eski kayıt";
        Assert.True((await Website(db).UpdateReservationAsync(edit)).Success);
        db.ChangeTracker.Clear();
        Assert.Null((await db.Reservations.SingleAsync(r => r.Id == id)).ChildAges);

        edit = (await Website(db).GetForEditAsync(id))!;
        edit.ChildCount = 1;
        var missing = await Website(db).UpdateReservationAsync(edit);
        Assert.False(missing.Success);
        Assert.Contains("yaşını", missing.Error);
        edit.ChildAges = [5];
        Assert.True((await Website(db).UpdateReservationAsync(edit)).Success);
        db.ChangeTracker.Clear();
        Assert.Equal("5", (await db.Reservations.SingleAsync(r => r.Id == id)).ChildAges);
    }

    [Fact]
    public async Task StaleEditFormIsRefusedAndNullVersionSkipsTheCheck()
    {
        await using var db = Db(Memory());
        var a = await RoomAsync(db);
        var b = await RoomAsync(db);
        var c = await RoomAsync(db);
        var id = await BookingAsync(db, a, ReservationStatus.Confirmed, 0);
        db.ChangeTracker.Clear();
        var stale = (await Website(db).GetForEditAsync(id))!;
        await Task.Delay(5); // a later save gets a later UpdatedAt

        var fresh = (await Website(db).GetForEditAsync(id))!;
        fresh.RoomId = b;
        Assert.True((await Website(db).UpdateReservationAsync(fresh)).Success);

        db.ChangeTracker.Clear();
        stale.GuestName = "Eski form";
        var refused = await Website(db).UpdateReservationAsync(stale);
        Assert.False(refused.Success);
        Assert.Equal(ChangedMeanwhile, refused.Error);
        db.ChangeTracker.Clear();
        var row = await db.Reservations.SingleAsync(r => r.Id == id);
        Assert.Equal((b, "Misafir"), (row.RoomId, row.GuestName));

        // Version = null (server-side follow-up edit) skips the version check.
        db.ChangeTracker.Clear();
        var followUp = (await Website(db).GetForEditAsync(id))!;
        await Website(db).UpdateStatusAsync(id, ReservationStatus.CheckedIn); // changes UpdatedAt meanwhile
        db.ChangeTracker.Clear();
        followUp.Version = null;
        followUp.RoomId = c;
        followUp.Status = ReservationStatus.CheckedIn;
        Assert.True((await Website(db).UpdateReservationAsync(followUp)).Success);
    }

    // ---------- New-customer rehearsal finding 5: no check-in before the check-in date ----------
    private const string CheckInTooEarly = "Önce tarihleri değiştirin.";

    [Fact]
    public async Task CheckInWaitsForTheCheckInDateUnlessTheDatesAreChangedFirst()
    {
        await using var db = Db(Memory());
        var roomId = await RoomAsync(db);
        var id = await BookingAsync(db, roomId, ReservationStatus.Confirmed, 5);
        db.ChangeTracker.Clear();

        foreach (var actor in new[] { ReservationStatusActor.Management, ReservationStatusActor.FrontDesk })
            Assert.Equal((false, CheckInTooEarly), await Website(db).UpdateStatusAsync(id, ReservationStatus.CheckedIn, actor));

        db.ChangeTracker.Clear();
        var form = (await Website(db).GetForEditAsync(id))!;
        form.Status = ReservationStatus.CheckedIn;
        Assert.Equal((false, CheckInTooEarly), await Website(db).UpdateReservationAsync(form));
        db.ChangeTracker.Clear();
        Assert.Equal(ReservationStatus.Confirmed, (await db.Reservations.SingleAsync(r => r.Id == id)).Status);

        // Moving the stay to today in the same edit makes the check-in valid.
        form = (await Website(db).GetForEditAsync(id))!;
        form.CheckInDate = DateTime.Today;
        form.Status = ReservationStatus.CheckedIn;
        Assert.Equal((true, (string?)null), await Website(db).UpdateReservationAsync(form));
        db.ChangeTracker.Clear();
        Assert.Equal(ReservationStatus.CheckedIn, (await db.Reservations.SingleAsync(r => r.Id == id)).Status);

        // Check-out has no date rule of its own.
        var early = await BookingAsync(db, roomId, ReservationStatus.Confirmed, 20);
        db.ChangeTracker.Clear();
        Assert.True((await Website(db).UpdateStatusAsync(early, ReservationStatus.CheckedOut)).Success);
    }

    [Fact]
    public async Task CheckInDateIsJudgedInTheHotelTimeZone()
    {
        // UTC+14 and UTC-12 are always on different calendar days: one date is "today" at one hotel and future at the other.
        const string east = "Pacific/Kiritimati", west = "Etc/GMT+12";
        var date = TenantTimeZone.NowIn(east).Date;
        await using var db = Db(Memory());
        var roomId = await RoomAsync(db);
        var reservation = Existing(roomId, date, ReservationStatus.Confirmed);
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.Equal((false, CheckInTooEarly), await Website(db, new ZonedTenant(west)).UpdateStatusAsync(reservation.Id, ReservationStatus.CheckedIn));
        db.ChangeTracker.Clear();
        Assert.True((await Website(db, new ZonedTenant(east)).UpdateStatusAsync(reservation.Id, ReservationStatus.CheckedIn)).Success);
    }

    private sealed record ZonedTenant(string TimeZoneId) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(SingleTenantCompatibility.TenantId, "hotel-a", "Hotel A", TimeZoneId);
        public TenantRole? Role => null;
        public string? UserId => null;
    }

    // ---------- AT2-H5-1 move vs status with an old pre-read (PostgreSQL) ----------
    [TenantDataIsolationTests.LocalSqlFact]
    public Task MoveAndStatusNeverRevertTheMove() => WithDatabaseAsync(async options =>
    {
        int a, b;
        await using (var setup = Db(options)) { a = await RoomAsync(setup); b = await RoomAsync(setup); }

        // Order 1 (deterministic): the status writer has already read room A and waits for A's lock while the move to
        // B commits. It must not act on the stale room.
        for (var round = 0; round < 3; round++)
        {
            int id;
            await using (var setup = Db(options)) id = await BookingAsync(setup, a, ReservationStatus.Confirmed, 20 + round * 3);
            await using var mover = Db(options);
            var edit = (await Website(mover).GetForEditAsync(id))!;
            edit.RoomId = b;
            await using var tx = await mover.Database.BeginTransactionAsync();
            await RoomAllocationLock.AcquireAsync(mover, [a, b]);
            var status = Task.Run(async () => { await using var db = Db(options); return await Website(db).UpdateStatusAsync(id, ReservationStatus.CheckedIn); });
            await WaitForLockWaiterAsync(options);
            Assert.True((await Website(mover).UpdateReservationAsync(edit)).Success);
            await tx.CommitAsync();
            var statusResult = await status.WaitAsync(Deadline);

            await using var verify = Db(options);
            var row = await verify.Reservations.AsNoTracking().SingleAsync(r => r.Id == id);
            Assert.Equal(b, row.RoomId);
            Assert.False(statusResult.Success);
            Assert.Equal(ChangedMeanwhile, statusResult.Error);
            Assert.Equal(ReservationStatus.Confirmed, row.Status);
        }

        // Order 2 (deterministic): check-in commits first; a move prepared before it is refused, a fresh one keeps both.
        {
            int id;
            await using (var setup = Db(options)) id = await BookingAsync(setup, a, ReservationStatus.Confirmed, 0);
            await using var mover = Db(options);
            var staleEdit = (await Website(mover).GetForEditAsync(id))!;
            staleEdit.RoomId = b;
            await Task.Delay(5);
            await using (var desk = Db(options))
                Assert.True((await Website(desk).UpdateStatusAsync(id, ReservationStatus.CheckedIn)).Success);
            mover.ChangeTracker.Clear();
            var stale = await Website(mover).UpdateReservationAsync(staleEdit);
            Assert.Equal((false, ChangedMeanwhile), stale);
            await using var check = Db(options);
            var row = await check.Reservations.AsNoTracking().SingleAsync(r => r.Id == id);
            Assert.Equal((a, ReservationStatus.CheckedIn), (row.RoomId, row.Status)); // nothing overwritten

            var freshEdit = (await Website(check).GetForEditAsync(id))!;
            freshEdit.RoomId = b;
            Assert.True((await Website(check).UpdateReservationAsync(freshEdit)).Success);
            await using var after = Db(options);
            row = await after.Reservations.AsNoTracking().SingleAsync(r => r.Id == id);
            Assert.Equal((b, ReservationStatus.CheckedIn), (row.RoomId, row.Status));
        }

        // Truly concurrent rounds: whoever wins, no write is lost and nothing reverts.
        for (var round = 0; round < 10; round++)
        {
            int id;
            await using (var setup = Db(options)) id = await BookingAsync(setup, a, ReservationStatus.Confirmed, -3 - round * 3);
            ReservationEditDto edit;
            await using (var read = Db(options)) { edit = (await Website(read).GetForEditAsync(id))!; edit.RoomId = b; }
            var results = await RunParallelAsync(options,
                db => Website(db).UpdateReservationAsync(edit),
                db => Website(db).UpdateStatusAsync(id, ReservationStatus.CheckedIn));
            await using var verify = Db(options);
            var row = await verify.Reservations.AsNoTracking().SingleAsync(r => r.Id == id);
            Assert.All(results.Where(r => !r.Success), r => Assert.Equal(ChangedMeanwhile, r.Error));
            Assert.Equal(results[0].Success ? b : a, row.RoomId);
            Assert.Equal(results[1].Success ? ReservationStatus.CheckedIn : ReservationStatus.Confirmed, row.Status);
            Assert.True(results[0].Success || results[1].Success, $"round {round}: both writers were refused");
        }
    });

    // ---------- AT2-H5-2 mark paid vs move (PostgreSQL) ----------
    [TenantDataIsolationTests.LocalSqlFact]
    public Task MarkPaidAndMoveNeverLoseEachOther() => WithDatabaseAsync(async options =>
    {
        int a, b;
        await using (var setup = Db(options)) { a = await RoomAsync(setup); b = await RoomAsync(setup); }
        for (var round = 0; round < 10; round++)
        {
            int id;
            await using (var setup = Db(options)) id = await BookingAsync(setup, a, ReservationStatus.Confirmed, 20 + round * 3);
            ReservationEditDto edit;
            await using (var read = Db(options)) { edit = (await Website(read).GetForEditAsync(id))!; edit.RoomId = b; }
            var results = await RunParallelAsync(options,
                db => Website(db).UpdateReservationAsync(edit),
                db => Website(db).MarkAsPaidAsync(id));
            await using var verify = Db(options);
            var row = await verify.Reservations.AsNoTracking().SingleAsync(r => r.Id == id);
            Assert.All(results.Where(r => !r.Success), r => Assert.Equal(ChangedMeanwhile, r.Error));
            Assert.Equal(results[0].Success ? b : a, row.RoomId);
            Assert.Equal(results[1].Success ? row.TotalPrice : 0m, row.PaidAmount);
            Assert.True(results[0].Success || results[1].Success, $"round {round}: both writers were refused");
        }
    });

    // ---------- AT2-H5-4 agency edit vs hotel change (PostgreSQL) ----------
    [TenantDataIsolationTests.LocalSqlFact]
    public Task AgencyEditLosesToAConcurrentHotelCancelOrMove() => WithDatabaseAsync(async options =>
    {
        int a, b, c, agencyId;
        await using (var setup = Db(options))
        {
            a = await RoomAsync(setup); b = await RoomAsync(setup); c = await RoomAsync(setup);
            var agency = new Agency { Name = "Test Acenta" };
            setup.Agencies.Add(agency);
            await setup.SaveChangesAsync();
            agencyId = agency.Id;
        }

        foreach (var hotelCancels in new[] { true, false })
        {
            int id;
            await using (var setup = Db(options))
            {
                var r = Existing(a, DateTime.Today.AddDays(hotelCancels ? 30 : 40), ReservationStatus.Pending);
                r.AgencyId = agencyId; r.Source = ReservationSources.Agency;
                setup.Reservations.Add(r);
                await setup.SaveChangesAsync();
                id = r.Id;
            }
            await using var hotel = Db(options);
            await using var tx = await hotel.Database.BeginTransactionAsync();
            await RoomAllocationLock.AcquireAsync(hotel, [a, b, c]);
            var checkIn = DateTime.Today.AddDays(hotelCancels ? 30 : 40);
            var agencyEdit = Task.Run(async () =>
            {
                await using var db = Db(options);
                return await new AgencyService(db, new BlockedDateService(db, Cache())).UpdateReservationAsync(agencyId, id,
                    new AgencyReservationUpdateDto { RoomId = c, CheckInDate = checkIn, CheckOutDate = checkIn.AddDays(2), GuestName = "Acenta", GuestCount = 2 });
            });
            await WaitForLockWaiterAsync(options);
            if (hotelCancels)
                Assert.True((await Website(hotel).UpdateStatusAsync(id, ReservationStatus.Cancelled)).Success);
            else
            {
                var move = (await Website(hotel).GetForEditAsync(id))!;
                move.RoomId = b;
                Assert.True((await Website(hotel).UpdateReservationAsync(move)).Success);
            }
            await tx.CommitAsync();
            var agencyResult = await agencyEdit.WaitAsync(Deadline);

            Assert.False(agencyResult.Success);
            Assert.Equal(AgencyChanged, agencyResult.Error);
            await using var verify = Db(options);
            var row = await verify.Reservations.AsNoTracking().SingleAsync(r => r.Id == id);
            if (hotelCancels) Assert.Equal((a, ReservationStatus.Cancelled), (row.RoomId, row.Status));
            else Assert.Equal((b, ReservationStatus.Pending), (row.RoomId, row.Status));
            Assert.NotEqual("Acenta", row.GuestName);
        }
    });

    // ---------- AT2-H3-2 both endpoints with the real service ----------
    [Theory]
    [InlineData(ReservationStatus.CheckedIn)]
    [InlineData(ReservationStatus.CheckedOut)]
    public async Task StaffCannotReopenACancelledBookingThroughEitherEndpoint(ReservationStatus target)
    {
        await using var db = Db(Memory());
        var roomId = await RoomAsync(db);
        var reservation = Existing(roomId, DateTime.Today.AddDays(-1), ReservationStatus.Cancelled);
        reservation.CheckOutDate = DateTime.Today.AddDays(2);
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var staff = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, "Staff"),
             new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "staff")], "Test"));

        var management = Prepare(new IVA.HotelManagement.Web.Controllers.Admin.ReservationManagementController(Website(db),
            NotificationDeliveryTests.Stub.For<IRoomService>(m => throw new InvalidOperationException(m.Name)),
            NotificationDeliveryTests.Stub.For<IRoomPricingService>(m => throw new InvalidOperationException(m.Name)),
            NotificationDeliveryTests.Stub.For<IReservationNotificationService>(_ => Task.CompletedTask),
            NotificationDeliveryTests.Stub.For<ISiteSettingService>(m => throw new InvalidOperationException(m.Name)),
            NotificationDeliveryTests.Stub.For<IReservationExcelExportService>(m => throw new InvalidOperationException(m.Name)),
            NotificationDeliveryTests.Stub.For<IPaymentManagementService>(m => throw new InvalidOperationException(m.Name)),
            NotificationDeliveryTests.Stub.For<IPermissionService>(_ => Task.FromResult(false))), staff);
        var viaList = Json(await management.UpdateStatus(reservation.Id, target));

        // Daily view rules: check-in only today, check-out only on past days; both reach the service.
        var day = target == ReservationStatus.CheckedIn ? DateTime.Today : DateTime.Today.AddDays(-1);
        var calendar = Prepare(new IVA.HotelManagement.Web.Controllers.Admin.CalendarController(
            NotificationDeliveryTests.Stub.For<ICalendarService>(m => throw new InvalidOperationException(m.Name)),
            new BlockedDateService(db, Cache()),
            NotificationDeliveryTests.Stub.For<ISiteSettingService>(m => throw new InvalidOperationException(m.Name)),
            NotificationDeliveryTests.Stub.For<IRoomService>(m => throw new InvalidOperationException(m.Name)),
            Website(db),
            NotificationDeliveryTests.Stub.For<IPermissionService>(_ => Task.FromResult(false)), db), staff);
        var viaCalendar = Json(await calendar.UpdateDailyStatus(reservation.Id, (int)target, day.ToString("yyyy-MM-dd")));

        foreach (var json in new[] { viaList, viaCalendar })
        {
            Assert.False(json.GetProperty("success").GetBoolean());
            Assert.Equal(FrontDeskDenied, json.GetProperty("message").GetString());
        }
        db.ChangeTracker.Clear();
        Assert.Equal(ReservationStatus.Cancelled, (await db.Reservations.SingleAsync()).Status);
    }

    private static T Prepare<T>(T controller, System.Security.Claims.ClaimsPrincipal user) where T : Microsoft.AspNetCore.Mvc.Controller
    {
        var http = new DefaultHttpContext { User = user };
        http.Request.Headers["X-Requested-With"] = "XMLHttpRequest";
        controller.ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = http };
        controller.TempData = new Microsoft.AspNetCore.Mvc.ViewFeatures.TempDataDictionary(http,
            NotificationDeliveryTests.Stub.For<Microsoft.AspNetCore.Mvc.ViewFeatures.ITempDataProvider>(_ => new Dictionary<string, object>()));
        return controller;
    }

    private static System.Text.Json.JsonElement Json(Microsoft.AspNetCore.Mvc.IActionResult result) =>
        System.Text.Json.JsonSerializer.SerializeToElement(Assert.IsType<Microsoft.AspNetCore.Mvc.JsonResult>(result).Value);

    // ---------- helpers ----------
    private static async Task WaitForLockWaiterAsync(DbContextOptions<ApplicationDbContext> options)
    {
        await using var probe = Db(options);
        var until = DateTime.UtcNow + Deadline;
        while (DateTime.UtcNow < until)
        {
            var waiting = await probe.Database.SqlQueryRaw<int>(
                "SELECT count(*)::int AS \"Value\" FROM pg_locks WHERE locktype = 'advisory' AND NOT granted").SingleAsync();
            if (waiting > 0) return;
            await Task.Delay(20);
        }
        throw new TimeoutException("The second writer never queued on the room lock.");
    }

    private static async Task<(bool Success, string? Error)[]> RunParallelAsync(DbContextOptions<ApplicationDbContext> options,
        params Func<ApplicationDbContext, Task<(bool Success, string? Error)>>[] work)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = work.Select(w => Task.Run(async () =>
        {
            await using var db = Db(options);
            await db.Database.OpenConnectionAsync();
            await gate.Task;
            return await w(db);
        })).ToArray();
        gate.SetResult();
        return await Task.WhenAll(tasks).WaitAsync(Deadline);
    }

    private static async Task WithDatabaseAsync(Func<DbContextOptions<ApplicationDbContext>, Task> test)
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            platform.Tenants.Add(new Tenant { Id = SingleTenantCompatibility.TenantId, Slug = "hotel-a", Name = "Hotel A", IsActive = true });
            await platform.SaveChangesAsync();
            await test(options);
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException();
            Npgsql.NpgsqlConnection.ClearAllPools();
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private static DbContextOptions<ApplicationDbContext> Memory() => new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning)).Options;
    private static ApplicationDbContext Db(DbContextOptions<ApplicationDbContext> options) => new(options, SingleTenantCompatibility.CreateContext());
    private static TenantMemoryCache Cache() => new(new MemoryCache(new MemoryCacheOptions()), SingleTenantCompatibility.CreateContext());

    private static async Task<int> RoomAsync(ApplicationDbContext db)
    {
        var room = new Room { Name = "Oda", RoomCode = Guid.NewGuid().ToString("N")[..8], Capacity = 4, BasePrice = 1000, IsActive = true };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        return room.Id;
    }

    private static async Task<int> BookingAsync(ApplicationDbContext db, int roomId, ReservationStatus status, int offset = 10)
    {
        var reservation = Existing(roomId, DateTime.Today.AddDays(offset), status);
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();
        return reservation.Id;
    }

    private static Reservation Existing(int roomId, DateTime checkIn, ReservationStatus status) => new()
    {
        RoomId = roomId, CheckInDate = checkIn, CheckOutDate = checkIn.AddDays(2), GuestName = "Misafir", GuestCount = 2,
        Status = status, Currency = "TL", TotalPrice = 2000
    };

    private static ReservationService Website(ApplicationDbContext db, ITenantContext? tenant = null)
    {
        var rooms = new RoomRepository(db);
        var cache = Cache();
        return new ReservationService(new ReservationRepository(db), rooms, new RoomPricingService(new RoomPricingRepository(db), rooms),
            new BlockedDateService(db, cache), new Translator(), new ExtraServiceService(db), cache, db, tenant: tenant);
    }

    private sealed class Translator : ITranslator
    {
        public string this[string key] => key;
        public string Lang => "tr";
        public bool IsRtl => false;
        public string NativeName => "Türkçe";
        public string FlagIcon => "";
        public string Url(string path) => "/tr" + path;
    }
}
