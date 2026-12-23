using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Microsoft.AspNetCore.Identity;

namespace IVA.HotelManagement.Tests;

public sealed class AgencyApprovalTests
{
    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid();
    private static readonly DateTime Day = DateTime.Today.AddDays(45);
    private static readonly DateTime Now = new(2026, 10, 27, 0, 0, 0, DateTimeKind.Utc);
    private static ApplicationDbContext Db(DbContextOptions<ApplicationDbContext> options, Guid? tenant = null) => new(options, new Scope(tenant ?? A));
    private static DbContextOptions<ApplicationDbContext> Memory() => new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options;
    private static AgencyService Service(ApplicationDbContext db, DateTime? now = null) => new(db,
        new BlockedDateService(db, new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), new Scope(db.CurrentTenantId))),
        new SubscriptionServiceTests.Frozen(new DateTimeOffset(now ?? Now)));
    private static AgencyReservationCreateDto Booking(int room, int offset = 0) => new() { RoomId = room, CheckInDate = Day.AddDays(offset), CheckOutDate = Day.AddDays(offset + 2), GuestName = "Synthetic guest", GuestCount = 2 };
    private static AgencyReservationUpdateDto Edit(int room) => new() { RoomId = room, CheckInDate = Day, CheckOutDate = Day.AddDays(3), GuestName = "Updated synthetic", GuestCount = 2 };
    private static AgencyCreateDto Definition(bool grant, bool active = true) => new() { Name = "Synthetic agency", IsActive = active, CanCreateConfirmedReservations = grant };
    private static async Task<(Agency Agency, Room Room)> Seed(ApplicationDbContext db, bool grant = false)
    {
        var agency = new Agency { Name = "Synthetic agency", CanCreateConfirmedReservations = grant, Users = [new() { Name = "Synthetic agent", Phone = "+90 (555) 000-0001" }] };
        var user = agency.Users.Single(); user.PasswordHash = new PasswordHasher<AgencyUser>().HashPassword(user, IsolatedSaasHost.Password);
        var room = new Room { Name = "Synthetic room", RoomCode = "101", BasePrice = 1000, Capacity = 4, BaseGuestCount = 2, IsActive = true };
        db.AddRange(agency, room); await db.SaveChangesAsync(); return (agency, room);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task GrantControlsCreateAndUpdateWithoutCollectingMoney(bool grant)
    {
        await using var db = Db(Memory()); var (agency, room) = await Seed(db, grant); var service = Service(db);
        var created = await service.CreateReservationAsync(agency.Id, Booking(room.Id), "Agent", "Synthetic");
        Assert.True(created.Success, created.Error); Assert.Equal(grant, created.AutoConfirmed);
        var row = await db.Reservations.SingleAsync(); Assert.Equal(grant ? ReservationStatus.Confirmed : ReservationStatus.Pending, row.Status);
        var updated = await service.UpdateReservationAsync(agency.Id, row.Id, Edit(room.Id));
        Assert.True(updated.Success, updated.Error); Assert.Equal(grant, updated.AutoConfirmed);
        Assert.Equal(grant ? ReservationStatus.Confirmed : ReservationStatus.Pending, row.Status);
        Assert.Equal(3000m, row.TotalPrice); Assert.Equal(0m, row.PaidAmount); Assert.Equal(ReservationSources.Agency, row.Source);
        Assert.Empty(await db.Payments.ToListAsync()); Assert.Empty(await db.PaymentEntries.ToListAsync());
    }

    [Fact]
    public async Task PermissionEditsDoNotRetroactivelyChangeBookingsAndReadFreshGrant()
    {
        var options = Memory(); await using var db = Db(options); var (agency, room) = await Seed(db, true); var service = Service(db);
        var first = await service.CreateReservationAsync(agency.Id, Booking(room.Id), null, null); Assert.True(first.AutoConfirmed);
        await using (var concurrent = Db(options)) Assert.True((await Service(concurrent).UpdateAsync(agency.Id, Definition(false))).Success);
        Assert.True(agency.CanCreateConfirmedReservations); // This context still holds the earlier tracked definition.
        Assert.Equal(ReservationStatus.Confirmed, (await db.Reservations.SingleAsync()).Status);
        var changed = await service.UpdateReservationAsync(agency.Id, first.ReservationId!.Value, Edit(room.Id));
        Assert.True(changed.Success); Assert.False(changed.AutoConfirmed); Assert.Equal(ReservationStatus.Pending, (await db.Reservations.SingleAsync()).Status);
        Assert.True((await service.UpdateAsync(agency.Id, Definition(true))).Success);
        Assert.Equal(ReservationStatus.Pending, (await db.Reservations.SingleAsync()).Status);
        Assert.True((await service.UpdateReservationAsync(agency.Id, first.ReservationId.Value, Edit(room.Id))).AutoConfirmed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(999)]
    public async Task RetiredBreakfastFeeIsIgnoredAndTariffChangesKeepExistingBookingSnapshot(decimal breakfast)
    {
        await using var db = Db(Memory()); var (agency, room) = await Seed(db, true);
        room.BreakfastPricePerPersonPerNight = breakfast;
        var plan = new RatePlan { Name = "Kahvaltılı", BoardType = BoardType.BedAndBreakfast, AdjustmentPercent = 20 };
        db.RatePlans.Add(plan); await db.SaveChangesAsync(); var service = Service(db);
        var input = Booking(room.Id); input.RatePlanId = plan.Id;
        var created = await service.CreateReservationAsync(agency.Id, input, null, null); Assert.True(created.Success, created.Error);
        var row = await db.Reservations.SingleAsync();
        Assert.Equal(2400m, row.TotalPrice); Assert.True(row.BreakfastIncluded);
        Assert.Equal(BoardType.BedAndBreakfast, row.BoardType); Assert.Equal(plan.Name, row.RatePlanName);
        room.BasePrice = 2000; room.BreakfastPricePerPersonPerNight = 900; await db.SaveChangesAsync();
        Assert.Equal(2400m, (await db.Reservations.SingleAsync()).TotalPrice);
        var next = Booking(room.Id, 5); next.RatePlanId = plan.Id;
        Assert.True((await service.CreateReservationAsync(agency.Id, next, null, null)).Success);
        Assert.Equal(4800m, (await db.Reservations.SingleAsync(r => r.Id != row.Id)).TotalPrice);
        var edit = Edit(room.Id); edit.CheckOutDate = input.CheckOutDate;
        Assert.True((await service.UpdateReservationAsync(agency.Id, row.Id, edit)).Success);
        Assert.Equal(4000m, row.TotalPrice); Assert.False(row.BreakfastIncluded); Assert.Null(row.RatePlanName);
        room.BasePrice = 3000; room.PriceIncludesBreakfast = true; await db.SaveChangesAsync();
        Assert.True((await service.UpdateReservationAsync(agency.Id, row.Id, edit)).Success);
        Assert.Equal(4000m, row.TotalPrice); Assert.Equal(BoardType.RoomOnly, row.BoardType);
        Assert.False(row.BreakfastIncluded); // Standard name-only edit preserves price and board snapshots.
        Assert.Empty(await db.PaymentEntries.ToListAsync());
    }

    [Theory]
    [InlineData("inactive")] [InlineData("foreign")] [InlineData("blocked")] [InlineData("minimum-stay")] [InlineData("zero-guests")]
    public async Task GrantCannotBypassTenantActivityAvailabilityOrStayRules(string failure)
    {
        var options = Memory(); await using var db = Db(options); var (agency, room) = await Seed(db, true); var form = Booking(room.Id);
        if (failure == "inactive") { agency.IsActive = false; await db.SaveChangesAsync(); }
        if (failure == "foreign") { await using var other = Db(options, B); form.RoomId = (await Seed(other, true)).Room.Id; }
        if (failure == "blocked") { db.BlockedDates.Add(new() { RoomId = room.Id, StartDate = Day, EndDate = Day.AddDays(2), Source = "Manual" }); await db.SaveChangesAsync(); }
        if (failure == "minimum-stay") Assert.True((await new StayRuleService(db).SetMinStayAsync([room.Id], Day, Day, 4)).Success);
        if (failure == "zero-guests") form.GuestCount = 0;
        var result = await Service(db).CreateReservationAsync(agency.Id, form, null, null);
        Assert.False(result.Success); Assert.False(result.AutoConfirmed); Assert.Null(result.ReservationId);
        Assert.Empty(await db.Reservations.ToListAsync());
    }

    [Fact]
    public async Task SuccessfulLoginUpdatesOnlyOwnAgencyAndTimestampNeverMovesBackwards()
    {
        var options = Memory(); await using var db = Db(options); var (agency, _) = await Seed(db, true);
        await using var other = Db(options, B); var foreign = (await Seed(other, true)).Agency;
        var login = await Service(db).LoginAsync("+905550000001", IsolatedSaasHost.Password); Assert.NotNull(login.Agency); Assert.Equal(Now, login.Agency.LastLoginAt);
        Assert.True(login.Agency.CanCreateConfirmedReservations); Assert.Null(foreign.LastLoginAt);
        Assert.NotNull((await Service(db, Now.AddHours(-1)).LoginAsync("+90 555 0000001", IsolatedSaasHost.Password)).Agency);
        Assert.Equal(Now, agency.LastLoginAt);
        Assert.NotNull((await Service(db, Now.AddHours(1)).LoginAsync("+905550000001", IsolatedSaasHost.Password)).Agency);
        Assert.Equal(Now.AddHours(1), agency.LastLoginAt);
    }

    [Theory]
    [InlineData("unknown")] [InlineData("inactive-agency")] [InlineData("inactive-user")] [InlineData("ambiguous")]
    public async Task FailedOrAmbiguousLoginDoesNotStampLastLogin(string failure)
    {
        await using var db = Db(Memory()); var (agency, _) = await Seed(db);
        if (failure == "inactive-agency") agency.IsActive = false;
        if (failure == "inactive-user") agency.Users.Single().IsActive = false;
        if (failure == "ambiguous") agency.Users.Add(new() { Name = "Duplicate", Phone = "+905550000001" });
        await db.SaveChangesAsync(); var result = await Service(db).LoginAsync(failure == "unknown" ? "missing" : "+905550000001", IsolatedSaasHost.Password);
        Assert.Null(result.Agency); Assert.Null(result.User); Assert.Null(agency.LastLoginAt);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task NotificationShowsCommittedApprovalStateAndEscapesNames(bool grant)
    {
        await using var db = Db(Memory()); var mail = new Mail(); var services = new ServiceCollection(); services.AddLogging();
        services.AddSingleton<IEmailService>(mail); services.AddSingleton<ISiteSettingService>(new SiteSettingService(db));
        services.AddSingleton(new NotificationDeliveryContext()); services.AddScoped<IReservationNotificationService, ReservationNotificationService>();
        services.AddSingleton<ITenantSiteAddress>(new FixedSiteAddress("https://agency-otel.example.com")); // bağlantı platform adresinden
        await using var provider = services.BuildServiceProvider(); using var scope = provider.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IReservationNotificationService>().SendAgencyReservationNotificationAsync(
            "synthetic@example.test", "<agency>", "<room>", Day, Day.AddDays(2), "<guest>", 2, false, 123, grant);
        Assert.Contains(grant ? "Onaylandı" : "Onay Bekliyor", mail.Subject);
        Assert.Contains(grant ? "https://agency-otel.example.com/Admin/ReservationManagement/Detail/123"
            : "https://agency-otel.example.com/Admin/Agency?highlight=123", mail.Html); // Acente A-a: onay bölümü
        Assert.Contains(grant ? "Ayrı otel onayı gerekmiyor" : "onaylayabilir ya da reddedebilirsiniz", mail.Html);
        Assert.DoesNotContain("<agency>", mail.Html); Assert.Contains("&lt;agency&gt;", mail.Html);
        Assert.DoesNotContain("<guest>", mail.Html); Assert.DoesNotContain("<room>", mail.Html);
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(false)] [InlineData(true)]
    public Task PostgreSqlCommittedRevocationOrDeactivationWinsAgainstWaitingBooking(bool deactivate) => WithDatabase(async (options, db) =>
    {
        var (agency, room) = await Seed(db, true); var pause = new PauseSave(false);
        await using var writer = Db(new DbContextOptionsBuilder<ApplicationDbContext>(options).AddInterceptors(pause).Options);
        await using var stale = Db(options); await stale.Agencies.SingleAsync();
        var updating = Service(writer).UpdateAsync(agency.Id, Definition(!deactivate ? false : true, !deactivate));
        await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var booking = Service(stale).CreateReservationAsync(agency.Id, Booking(room.Id), null, null);
        try
        {
            await WaitForGate(db); Assert.False(booking.IsCompleted);
            await using var other = Db(options, B); var seed = await Seed(other, true);
            Assert.True((await Service(other).CreateReservationAsync(seed.Agency.Id, Booking(seed.Room.Id), null, null)).Success);
        }
        finally { pause.Release.TrySetResult(); }
        Assert.True((await updating).Success); var result = await booking;
        Assert.False(result.AutoConfirmed); Assert.Equal(!deactivate, result.Success);
        Assert.Equal(deactivate ? 0 : 1, await db.Reservations.CountAsync());
        if (!deactivate) Assert.Equal(ReservationStatus.Pending, (await db.Reservations.SingleAsync()).Status);
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlBookingKeepsPermissionGateUntilCommitThenLaterRevocationDoesNotRewriteIt() => WithDatabase(async (options, db) =>
    {
        var (agency, room) = await Seed(db, true); var pause = new PauseSave(true);
        await using var writer = Db(new DbContextOptionsBuilder<ApplicationDbContext>(options).AddInterceptors(pause).Options);
        var booking = Service(writer).CreateReservationAsync(agency.Id, Booking(room.Id), null, null);
        await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await using var admin = Db(options); var editing = Service(admin).UpdateAsync(agency.Id, Definition(false));
        try { await WaitForGate(db); Assert.False(editing.IsCompleted); Assert.Empty(await db.Reservations.ToListAsync()); }
        finally { pause.Release.TrySetResult(); }
        Assert.True((await booking).AutoConfirmed); Assert.True((await editing).Success);
        Assert.Equal(ReservationStatus.Confirmed, (await db.Reservations.AsNoTracking().SingleAsync()).Status);
        Assert.False((await Service(db).CreateReservationAsync(agency.Id, Booking(room.Id, 5), null, null)).AutoConfirmed);
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlFailedReservationRollsBackAndReleasesAgencyGateForRetry() => WithDatabase(async (options, db) =>
    {
        var (agency, room) = await Seed(db, true); var fail = new FailSave();
        await using var writer = Db(new DbContextOptionsBuilder<ApplicationDbContext>(options).AddInterceptors(fail).Options);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(writer).CreateReservationAsync(agency.Id, Booking(room.Id), null, null));
        Assert.Empty(writer.ChangeTracker.Entries()); Assert.Empty(await db.Reservations.ToListAsync());
        Assert.True((await Service(writer).CreateReservationAsync(agency.Id, Booking(room.Id), null, null)).AutoConfirmed);
        Assert.Empty(await db.PaymentEntries.ToListAsync());
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlLoginStampIsMonotonicAndDefinitionEditsDoNotOverwriteIt() => WithDatabase(async (options, db) =>
    {
        var (agency, _) = await Seed(db, true); await using var stale = Db(options); await stale.Agencies.SingleAsync();
        await using (var first = Db(options)) Assert.NotNull((await Service(first, Now.AddHours(1)).LoginAsync("+905550000001", IsolatedSaasHost.Password)).Agency);
        await using (var older = Db(options)) Assert.NotNull((await Service(older, Now).LoginAsync("+905550000001", IsolatedSaasHost.Password)).Agency);
        Assert.True((await Service(stale).UpdateAsync(agency.Id, Definition(false))).Success);
        var current = await db.Agencies.AsNoTracking().SingleAsync(); Assert.Equal(Now.AddHours(1), current.LastLoginAt); Assert.False(current.CanCreateConfirmedReservations);
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PostgreSqlUpgrade41To42KeepsExistingAgencyConservativeAndReservationsUnchanged()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = Sql(database); await using var db = Db(options);
        try
        {
            var migrator = db.GetService<IMigrator>(); await migrator.MigrateAsync("20261026123634_ExpandRoomDescriptions");
            await LegacyTenantRows.InsertAsync(db, A, "a", "A");
            // The current entity has two new columns; seed the previous schema explicitly.
            await db.Database.ExecuteSqlRawAsync("""INSERT INTO "Agencies" ("TenantId","Name","IsActive","CreatedAt") VALUES ({0},'Existing agency',true,{1})""", A, Now);
            var legacyId = await db.Agencies.Select(a => a.Id).SingleAsync();
            var room = new Room { RoomCode = "101", Name = "Existing room", BasePrice = 125, Description = new string('ğ', 4000) };
            db.Rooms.Add(room); await db.SaveChangesAsync();
            // Güncel model sonraki migration'ın (AddRatePlanBoardType) rezervasyon sütununu da yazar/okur; bu tarihsel
            // testte boş sütun geçici açılır (veritabanı test sonunda silinir).
            await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "Reservations" ADD "BoardType" integer NULL""");
            db.Reservations.Add(new() { AgencyId = legacyId, RoomId = room.Id, GuestName = "Existing synthetic guest", GuestCount = 2,
                CheckInDate = Day, CheckOutDate = Day.AddDays(2), Status = ReservationStatus.Confirmed, Source = ReservationSources.Agency, TotalPrice = 250 });
            await db.SaveChangesAsync();
            await migrator.MigrateAsync("20261026224358_AddAgencyConfirmationAndLastLogin"); Assert.Equal(42, (await db.Database.GetAppliedMigrationsAsync()).Count()); Assert.False(db.Database.HasPendingModelChanges());
            var agency = await db.Agencies.SingleAsync(); Assert.False(agency.CanCreateConfirmedReservations); Assert.Null(agency.LastLoginAt);
            Assert.Equal("Existing agency", agency.Name); Assert.True(agency.IsActive);
            var reservation = await db.Reservations.SingleAsync(); Assert.Equal(ReservationStatus.Confirmed, reservation.Status); Assert.Equal(250, reservation.TotalPrice); Assert.Equal(legacyId, reservation.AgencyId);
            Assert.Equal(new string('ğ', 4000), (await db.Rooms.SingleAsync()).Description); Assert.Empty(await db.PaymentEntries.ToListAsync());
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    private static async Task WaitForGate(ApplicationDbContext db)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            if (await db.Database.SqlQueryRaw<int>("""SELECT count(*)::int AS "Value" FROM pg_locks WHERE database = (SELECT oid FROM pg_database WHERE datname = current_database()) AND locktype = 'advisory' AND NOT granted""").SingleAsync() > 0) return;
            await Task.Delay(50);
        }
        Assert.Fail("Expected a PostgreSQL advisory-lock waiter.");
    }
    private static DbContextOptions<ApplicationDbContext> Sql(string database) => new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
    private static async Task WithDatabase(Func<DbContextOptions<ApplicationDbContext>, ApplicationDbContext, Task> test)
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N"); var options = Sql(database); await using var db = Db(options);
        try { await db.Database.MigrateAsync(); db.Tenants.AddRange(new Tenant { Id = A, Slug = "a", Name = "A" }, new Tenant { Id = B, Slug = "b", Name = "B" }); await db.SaveChangesAsync(); await test(options, db); }
        finally { await db.Database.EnsureDeletedAsync(); }
    }
    private sealed record Scope(Guid Id) : ITenantContext
    {
        public bool IsResolved => true; public TenantIdentity Tenant => new(Id, "synthetic", "Synthetic"); public TenantRole? Role => null; public string? UserId => null;
    }
    private sealed class PauseSave(bool booking) : SaveChangesInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data, InterceptionResult<int> result, CancellationToken ct = default)
        {
            var pending = booking ? data.Context!.ChangeTracker.Entries<Reservation>().Any(e => e.State == EntityState.Added)
                : data.Context!.ChangeTracker.Entries<Agency>().Any(e => e.State == EntityState.Modified);
            if (pending) { Entered.TrySetResult(); await Release.Task.WaitAsync(ct); } return result;
        }
    }
    private sealed class FailSave : SaveChangesInterceptor
    {
        private bool fail = true;
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (fail && data.Context!.ChangeTracker.Entries<Reservation>().Any(e => e.State == EntityState.Added)) { fail = false; throw new InvalidOperationException("Synthetic reservation failure"); }
            return base.SavingChangesAsync(data, result, ct);
        }
    }
    private sealed class Mail : IEmailService
    {
        public string Subject = "", Html = ""; public Task<bool> IsEnabledAsync() => Task.FromResult(true);
        public Task<(bool Success, string? Error)> SendEmailAsync(string toEmail, string toName, string subject, string htmlBody)
        { Subject = subject; Html = htmlBody; return Task.FromResult((true, (string?)null)); }
    }
}
