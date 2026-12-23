using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Pansiyon tipi (docs/RATE_PLAN_BOARD_TYPES.md, ikinci aşama). Korunan kurallar:
//   • Standart'ın tipi odanın kahvaltı kutusundan; tipi boş plan "Standart'la aynı" öğünü sunar.
//   • Standart'la aynı öğünü pahalıya satan plan o odada misafire sunulmaz; panel bilerek seçebilir.
//   • Etkin tip rezervasyona dondurulur; plan sonradan değişse de kayıt değişmez.
//   • Çevrilmemiş plan adı yabancı dilde pansiyon adına düşer; Türkçe not yabancı dilde görünmez.
//   • Channex meal_type: tipteki odaların kutusundan; karışıksa "none".
public sealed class RatePlanBoardTypeTests
{
    // ===== SAF KURALLAR =====

    [Theory]
    [InlineData(null, false, BoardType.RoomOnly)]
    [InlineData(null, true, BoardType.BedAndBreakfast)]
    [InlineData(BoardType.HalfBoard, false, BoardType.HalfBoard)]
    [InlineData(BoardType.RoomOnly, true, BoardType.RoomOnly)]
    public void Effective_board_is_plan_board_or_room_standard(BoardType? plan, bool breakfast, BoardType expected) =>
        Assert.Equal(expected, BoardTypes.Effective(plan, breakfast));

    [Theory]
    [InlineData(BoardType.BedAndBreakfast, 10, false, true, true)]     // aynı öğün, pahalı → gizli
    [InlineData(BoardType.BedAndBreakfast, 10, true, true, false)]     // iade edilmez → koşul farkı, görünür
    [InlineData(BoardType.BedAndBreakfast, -10, false, true, false)]   // ucuz → görünür
    [InlineData(BoardType.BedAndBreakfast, 10, false, false, false)]   // kahvaltısız odada kahvaltı eklenir → görünür
    [InlineData(null, 10, false, true, false)]                         // tipi boş plan kurala girmez
    [InlineData(BoardType.HalfBoard, 30, false, true, false)]
    public void Hidden_rule_only_hits_a_pricier_copy_of_the_same_board(BoardType? plan, int pct, bool nr, bool breakfast, bool hidden) =>
        Assert.Equal(hidden, BoardTypes.HiddenForRoom(plan, pct, nr, breakfast));

    [Fact]
    public void Describe_uses_frozen_code_and_falls_back_to_legacy_breakfast()
    {
        Assert.Equal("board.half_board — board.half_board_desc", BoardTypes.Describe(BoardType.HalfBoard, false, k => k));
        Assert.Equal("board.legacy_breakfast", BoardTypes.Describe(null, true, k => k));
        Assert.Null(BoardTypes.Describe(null, false, k => k));
        Assert.Equal("Yarım Pansiyon — Kahvaltı ve akşam yemeği", BoardTypes.DescribeTurkish(BoardType.HalfBoard, false));
        Assert.Equal("Kahvaltı dahil (eski kayıt)", BoardTypes.DescribeTurkish(null, true));
        Assert.Equal(new[] { "room_only", "bed_and_breakfast", "half_board", "full_board", "all_inclusive" },
            BoardTypes.All.Select(BoardTypes.ChannexMealType));
    }

    [Fact]
    public void Channex_meal_type_follows_member_breakfast_and_is_none_when_mixed()
    {
        Room R(bool b) => new() { PriceIncludesBreakfast = b };
        Assert.Equal("bed_and_breakfast", ChannexSyncService.StandardMealType([R(true), R(true)]));
        Assert.Equal("room_only", ChannexSyncService.StandardMealType([R(false)]));
        Assert.Equal("none", ChannexSyncService.StandardMealType([R(true), R(false)]));
    }

    [Fact]
    public void Channex_meal_type_is_off_by_default()
    {
        Assert.False(new ChannexOptions().SendMealType);
    }

    [Fact]
    public async Task Policy_summary_names_the_meal_scope_of_a_board_plan()
    {
        await using var db = Db(Memory());
        var policies = Policies(db);
        var policy = await policies.ResolveAsync(DateTime.Today.AddDays(60), 2);
        var nr = new ActiveRatePlan(2, "Kahvaltılı İade Edilmez", "Kahvaltılı İade Edilmez", -10, true, BoardType.BedAndBreakfast);
        Assert.StartsWith("Kahvaltılı İade Edilmez (board.bed_and_breakfast_desc): policy.non_refundable", policies.BuildSummaryText(policy, nr));
        var plain = new ActiveRatePlan(3, "İade edilmez", "İade edilmez", -10, true);
        Assert.StartsWith("İade edilmez: policy.non_refundable", policies.BuildSummaryText(policy, plain));
    }

    // ===== PLAN SERVİSİ =====

    [Fact]
    public async Task Board_plans_validate_translate_and_warn()
    {
        await using var db = Db(Memory());
        await SeedLanguagesAsync(db);
        db.Rooms.AddRange(Room(breakfast: true), Room(breakfast: false));
        await db.SaveChangesAsync();
        var service = Plans(db);

        // %0 yalnız pansiyon tipi seçiliyse; geçersiz tip ve uzun not reddedilir.
        var zero = await service.CreateAsync(new RatePlanDto { Name = "Aynı", AdjustmentPercent = 0, IsActive = true });
        Assert.False(zero.Success);
        Assert.Contains("öğün seçin", zero.Error);   // 23.11.2026: Fiyatlar sayfasının sözcükleri
        Assert.False((await service.CreateAsync(new RatePlanDto { Name = "X", AdjustmentPercent = 5, BoardType = (BoardType)99, IsActive = true })).Success);
        Assert.False((await service.CreateAsync(new RatePlanDto { Name = "X", AdjustmentPercent = 5, IncludesNote = new string('a', 201), IsActive = true })).Success);
        Assert.Equal(0, await db.RatePlans.CountAsync());

        Assert.True((await service.CreateAsync(new RatePlanDto
        {
            Name = "Yarım Pansiyon", AdjustmentPercent = 30, BoardType = BoardType.HalfBoard, IsActive = true, SortOrder = 1,
            IncludesNote = "  Akşam yemeği 19:00–21:30  ",
            Translations = [new() { LangCode = "en", IncludesNote = "Dinner 7–9.30 pm" }]
        })).Success);
        Assert.True((await service.CreateAsync(new RatePlanDto
        {
            Name = "Oda Kahvaltı İade Edilmez", AdjustmentPercent = 0, BoardType = BoardType.BedAndBreakfast, NonRefundable = true,
            IsActive = true, SortOrder = 2
        })).Success);
        Assert.True((await service.CreateAsync(new RatePlanDto
        {
            Name = "Kahvaltılı", AdjustmentPercent = 15, BoardType = BoardType.BedAndBreakfast, IsActive = true, SortOrder = 3
        })).Success);
        // Ad çevirisi boş, not dolu: satır yine kalır.
        Assert.Equal(1, await db.RatePlanTranslations.CountAsync());
        Assert.Equal("Akşam yemeği 19:00–21:30", (await db.RatePlans.SingleAsync(p => p.SortOrder == 1)).IncludesNote);

        var tr = await service.GetActiveAsync();
        Assert.Equal(new[] { "Yarım Pansiyon", "Oda Kahvaltı İade Edilmez", "Kahvaltılı" }, tr.Select(p => p.DisplayName));
        Assert.Equal(BoardType.HalfBoard, tr[0].Board);
        Assert.Equal("Akşam yemeği 19:00–21:30", tr[0].IncludesNote);

        // Çevrilmemiş ad: pansiyon adı (iade edilmezse ekli); not yalnız çevirisi varsa.
        var en = await Plans(db, "en").GetActiveAsync();
        Assert.Equal("board.half_board", en[0].DisplayName);
        Assert.Equal("Dinner 7–9.30 pm", en[0].IncludesNote);
        Assert.Equal("board.bed_and_breakfast · rateplan.non_refundable_badge", en[1].DisplayName);
        Assert.Null(en[2].IncludesNote);
        Assert.Equal("Yarım Pansiyon", en[0].Name);

        // Panel uyarısı: kahvaltılı odada "Kahvaltılı +%15" gizlenir.
        var all = await service.GetAllAsync();
        var pricier = all.Single(p => p.Name == "Kahvaltılı");
        Assert.Contains(pricier.Warnings, w => w.Contains("1 odada bu plan gösterilmez"));
        Assert.Empty(all.Single(p => p.Name == "Yarım Pansiyon").Warnings);
        Assert.Equal("Dinner 7–9.30 pm", all[0].Translations.Single(t => t.LangCode == "en").IncludesNote);
    }

    // ===== REZERVASYON =====

    [Fact]
    public async Task Effective_board_is_frozen_and_hidden_plan_is_refused_only_for_guests()
    {
        await using var db = Db(Memory());
        await SeedLanguagesAsync(db);
        var plain = Room(breakfast: false);
        var breakfast = Room(breakfast: true);
        db.Rooms.AddRange(plain, breakfast);
        await db.SaveChangesAsync();
        var plans = Plans(db);
        Assert.True((await plans.CreateAsync(new RatePlanDto { Name = "Yarım Pansiyon", AdjustmentPercent = 30, BoardType = BoardType.HalfBoard, IsActive = true })).Success);
        Assert.True((await plans.CreateAsync(new RatePlanDto { Name = "Kahvaltılı", AdjustmentPercent = 15, BoardType = BoardType.BedAndBreakfast, IsActive = true })).Success);
        Assert.True((await plans.CreateAsync(new RatePlanDto { Name = "Erken", AdjustmentPercent = -10, IsActive = true })).Success);
        var half = (await db.RatePlans.SingleAsync(p => p.Name == "Yarım Pansiyon")).Id;
        var bb = (await db.RatePlans.SingleAsync(p => p.Name == "Kahvaltılı")).Id;
        var early = (await db.RatePlans.SingleAsync(p => p.Name == "Erken")).Id;
        var reservations = Website(db, Policies(db), plans);
        var day = DateTime.Today.AddDays(40);

        async Task<Reservation> Book(int roomId, int? planId, int offset, bool admin = false)
        {
            var dto = Booking(roomId, day.AddDays(offset), planId);
            dto.IsAdminOverride = admin;
            var (ok, error, id) = await reservations.CreateReservationAsync(dto);
            Assert.True(ok, error);
            return await db.Reservations.AsNoTracking().SingleAsync(r => r.Id == id);
        }

        Assert.Equal(BoardType.RoomOnly, (await Book(plain.Id, null, 0)).BoardType);
        Assert.Equal(BoardType.BedAndBreakfast, (await Book(breakfast.Id, null, 0)).BoardType);
        Assert.Equal(BoardType.BedAndBreakfast, (await Book(breakfast.Id, early, 5)).BoardType);   // tipi boş → Standart'ınki
        var halfRes = await Book(plain.Id, half, 5);
        Assert.Equal(BoardType.HalfBoard, halfRes.BoardType);
        Assert.Equal(3900, halfRes.TotalPrice);
        Assert.Equal(BoardType.BedAndBreakfast, (await Book(plain.Id, bb, 10)).BoardType);         // kahvaltısız odada sunulur

        // Kahvaltılı odada "Kahvaltılı +%15" misafire sunulmaz; panel seçebilir.
        var refused = await reservations.CreateReservationAsync(Booking(breakfast.Id, day.AddDays(10), bb));
        Assert.False(refused.Success);
        Assert.Equal("Seçilen fiyat seçeneği artık sunulmuyor. Lütfen yeniden seçin.", refused.Error);
        Assert.Equal(BoardType.BedAndBreakfast, (await Book(breakfast.Id, bb, 10, admin: true)).BoardType);

        // Dondurma: plan tipi değişse de kayıt ve onay aynı kalır.
        var plan = await db.RatePlans.SingleAsync(p => p.Id == half);
        plan.BoardType = BoardType.FullBoard;
        await db.SaveChangesAsync();
        var confirmation = (await reservations.GetConfirmationAsync(halfRes.Id))!;
        Assert.Equal(BoardType.HalfBoard, confirmation.BoardType);
        Assert.False(confirmation.BreakfastIncluded);
    }

    [Fact]
    public async Task Group_booking_freezes_each_room_board_from_its_own_breakfast_setting()
    {
        await using var db = Db(Memory());
        await SeedLanguagesAsync(db);
        var plain = Room(breakfast: false);
        var breakfast = Room(breakfast: true);
        db.Rooms.AddRange(plain, breakfast);
        await db.SaveChangesAsync();
        var plans = Plans(db);
        Assert.True((await plans.CreateAsync(new RatePlanDto { Name = "İade edilmez", AdjustmentPercent = -10, NonRefundable = true, IsActive = true })).Success);
        var planId = (await db.RatePlans.SingleAsync()).Id;
        var day = DateTime.Today.AddDays(40);
        var rooms = new[] { Booking(plain.Id, day, planId), Booking(breakfast.Id, day, planId) };
        foreach (var room in rooms) { room.ExternalId = "GRP-BOARD001"; room.PolicyGuestCount = 4; }

        var (ok, error, ids) = await Website(db, Policies(db), plans).CreateGroupReservationAsync(rooms);
        Assert.True(ok, error);
        var saved = await db.Reservations.AsNoTracking().Where(r => ids.Contains(r.Id)).OrderBy(r => r.Id).ToListAsync();
        Assert.Equal(new BoardType?[] { BoardType.RoomOnly, BoardType.BedAndBreakfast }, saved.Select(r => r.BoardType));
    }

    [Fact]
    public async Task Quote_carries_the_room_board()
    {
        await using var db = Db(Memory());
        await SeedLanguagesAsync(db);
        var room = Room(breakfast: true);
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        var plans = Plans(db);
        Assert.True((await plans.CreateAsync(new RatePlanDto { Name = "Her Şey Dahil", AdjustmentPercent = 80, BoardType = BoardType.AllInclusive, IsActive = true })).Success);
        var planId = (await db.RatePlans.SingleAsync()).Id;
        var reservations = Website(db, Policies(db), plans);

        var standard = await reservations.QuoteAsync([Booking(room.Id, DateTime.Today.AddDays(40), null)]);
        Assert.True(standard.Success, standard.Error);
        Assert.Equal(BoardType.BedAndBreakfast, standard.Rooms.Single().Board);
        var allInclusive = await reservations.QuoteAsync([Booking(room.Id, DateTime.Today.AddDays(40), planId)]);
        Assert.True(allInclusive.Success, allInclusive.Error);
        Assert.Equal(BoardType.AllInclusive, allInclusive.Rooms.Single().Board);
    }

    // ===== MIGRATION 47 ↔ 48 (PostgreSQL) =====

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Board_type_migration_round_trip_keeps_rows_and_adds_only_nullable_columns()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var tenant = Guid.NewGuid();
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            Assert.False(platform.Database.HasPendingModelChanges());
            platform.Tenants.Add(new Tenant { Id = tenant, Slug = "board", Name = "Board", IsActive = true });
            await platform.SaveChangesAsync();
            await using (var hotel = new ApplicationDbContext(options, new TestTenant(tenant)))
            {
                hotel.RatePlans.AddRange(
                    new RatePlan { Name = "Eski plan", AdjustmentPercent = -10, IsActive = true },
                    new RatePlan { Name = "Yarım Pansiyon", AdjustmentPercent = 30, BoardType = BoardType.HalfBoard, IncludesNote = "Akşam", IsActive = true });
                await hotel.SaveChangesAsync();
            }

            var columns = await BoardColumnsAsync(platform);
            Assert.Equal(new[]
            {
                "RatePlanTranslations.IncludesNote:YES", "RatePlans.BoardType:YES", "RatePlans.IncludesNote:YES", "Reservations.BoardType:YES"
            }, columns);

            var migrations = platform.Database.GetMigrations().ToArray();
            var index = Array.FindIndex(migrations, m => m.EndsWith("_AddRatePlanBoardType", StringComparison.Ordinal));
            // Sonraki migration'lar (ör. AddReleaseCandidates) bu geri alma/yeniden kurma turunda birlikte geri alınır.
            Assert.True(index > 0);
            await platform.GetService<IMigrator>().MigrateAsync(migrations[index - 1]);
            Assert.Empty(await BoardColumnsAsync(platform));
            Assert.Equal(2, await platform.Database.SqlQueryRaw<int>("SELECT count(*)::integer AS \"Value\" FROM \"RatePlans\"").SingleAsync());

            await platform.GetService<IMigrator>().MigrateAsync(migrations[index]);
            Assert.Equal(columns, await BoardColumnsAsync(platform));
            // Güncel model sonraki migration'ların sütunlarını da okur (ör. RatePlans.SellOnChannels): önce en sona kurulur.
            await platform.GetService<IMigrator>().MigrateAsync();
            await using (var hotel = new ApplicationDbContext(options, new TestTenant(tenant)))
            {
                var plans = await hotel.RatePlans.AsNoTracking().OrderBy(p => p.Id).ToListAsync();
                Assert.Equal(new[] { "Eski plan", "Yarım Pansiyon" }, plans.Select(p => p.Name));
                Assert.All(plans, p => Assert.Null(p.BoardType));   // geri alma veriyi siler; yeniden kurulumda boş sütun
                Assert.All(plans, p => Assert.Null(p.IncludesNote));
            }
            await platform.GetService<IMigrator>().MigrateAsync();
            Assert.Empty(await platform.Database.GetPendingMigrationsAsync());
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException("Invalid test database target.");
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private static Task<List<string>> BoardColumnsAsync(ApplicationDbContext db) => db.Database.SqlQueryRaw<string>(
        "SELECT table_name || '.' || column_name || ':' || is_nullable AS \"Value\" FROM information_schema.columns " +
        "WHERE (table_name IN ('RatePlans', 'Reservations') AND column_name = 'BoardType') " +
        "OR (table_name IN ('RatePlans', 'RatePlanTranslations') AND column_name = 'IncludesNote')")
        .OrderBy(s => s).ToListAsync();

    // ===== YARDIMCILAR =====

    private static Room Room(bool breakfast) => new()
    {
        Name = "Oda", RoomCode = Guid.NewGuid().ToString("N")[..8], Capacity = 4, BasePrice = 1000, IsActive = true,
        PriceIncludesBreakfast = breakfast
    };

    private static ReservationCreateDto Booking(int roomId, DateTime checkIn, int? planId) => new()
    {
        RoomId = roomId, CheckInDate = checkIn, CheckOutDate = checkIn.AddDays(3),
        GuestName = "Misafir", GuestPhone = "5551112233", GuestCount = 2, RatePlanId = planId
    };

    private static DbContextOptions<ApplicationDbContext> Memory() => new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning)).Options;

    private static ApplicationDbContext Db(DbContextOptions<ApplicationDbContext> options) => new(options, SingleTenantCompatibility.CreateContext());

    private static async Task SeedLanguagesAsync(ApplicationDbContext db)
    {
        db.Languages.AddRange(
            new Language { Code = "tr", Name = "Türkçe", NativeName = "Türkçe", IsActive = true, IsDefault = true, DisplayOrder = 1 },
            new Language { Code = "en", Name = "English", NativeName = "English", IsActive = true, DisplayOrder = 2 },
            new Language { Code = "ar", Name = "Arabic", NativeName = "العربية", IsActive = true, DisplayOrder = 3 });
        await db.SaveChangesAsync();
    }

    private static RatePlanService Plans(ApplicationDbContext db, string lang = "tr") => new(db, new KeyTranslator(lang));

    private static CancellationPolicyService Policies(ApplicationDbContext db)
    {
        var rooms = new RoomRepository(db);
        return new CancellationPolicyService(db, new FakeSettings([]),
            new RoomPricingService(new RoomPricingRepository(db), rooms), new KeyTranslator("tr"));
    }

    private static ReservationService Website(ApplicationDbContext db, ICancellationPolicyService policies, IRatePlanService plans)
    {
        var rooms = new RoomRepository(db);
        var cache = new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), SingleTenantCompatibility.CreateContext());
        return new ReservationService(new ReservationRepository(db), rooms, new RoomPricingService(new RoomPricingRepository(db), rooms),
            new BlockedDateService(db, cache), new KeyTranslator("tr"), new ExtraServiceService(db), cache, db, policies, plans);
    }

    private sealed class FakeSettings(Dictionary<string, string?> values) : ISiteSettingService
    {
        public Task<string?> GetValueAsync(string key) => Task.FromResult(values.GetValueOrDefault(key));
        public Task<Dictionary<string, string?>> GetAllAsync() => Task.FromResult(new Dictionary<string, string?>(values));
        public Task SetValueAsync(string key, string? value)
        {
            values[key] = value;
            return Task.CompletedTask;
        }
    }

    private sealed class KeyTranslator(string lang) : ITranslator
    {
        public string this[string key] => key;
        public string Lang => lang;
        public bool IsRtl => lang == "ar";
        public string NativeName => lang;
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
