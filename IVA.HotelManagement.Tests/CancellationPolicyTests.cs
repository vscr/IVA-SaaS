using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Heritage: sezon bazlı iptal/ön ödeme koşulu. Korunan iki kural:
//   • Koşul rezervasyon anında DONDURULUR — otel sonradan değiştirse de rezervasyon değişmez.
//   • Sistem TAZMİNAT HESAPLAMAZ; grup/no-show değerleri yalnız metin üretir.
public sealed class CancellationPolicyTests
{
    private static readonly GroupPolicySettings DefaultGroup =
        new(Threshold: 11, FreeCancellationDays: 21, PartialRefundDays: 14,
            CompensationText: "2/3", NoShowMaxNights: 3);

    private static CancellationSeason Season(
        int id, string name, string start, string end,
        int freeDays, int nights, int sortOrder = 0) =>
        new(id, name, DateTime.Parse(start), DateTime.Parse(end), freeDays, nights, null, sortOrder);

    // ===== ÇÖZÜMLEME (saf) =====

    [Fact]
    public void Season_matching_the_check_in_date_applies()
    {
        var seasons = new[]
        {
            Season(1, "Yüksek Sezon", "2026-06-15", "2026-09-15", freeDays: 30, nights: 3),
            Season(2, "Düşük Sezon", "2026-09-16", "2026-12-31", freeDays: 14, nights: 1)
        };

        var high = CancellationPolicyResolver.Resolve(seasons, new DateTime(2026, 7, 10), 2, DefaultGroup);
        var low = CancellationPolicyResolver.Resolve(seasons, new DateTime(2026, 10, 1), 2, DefaultGroup);

        Assert.Equal(("Yüksek Sezon", 30, 3), (high.Name, high.FreeCancellationDays, high.PrepaymentNights));
        Assert.Equal(("Düşük Sezon", 14, 1), (low.Name, low.FreeCancellationDays, low.PrepaymentNights));
    }

    [Fact]
    public void Season_bounds_are_inclusive_and_lower_sort_order_wins()
    {
        var seasons = new[]
        {
            Season(1, "Genel Yaz", "2026-06-15", "2026-09-15", 14, 1, sortOrder: 5),
            Season(2, "Bayram", "2026-07-01", "2026-07-10", 45, 4, sortOrder: 1)
        };

        Assert.Equal("Genel Yaz", CancellationPolicyResolver.Resolve(seasons, new DateTime(2026, 6, 15), 2, DefaultGroup).Name);
        Assert.Equal("Genel Yaz", CancellationPolicyResolver.Resolve(seasons, new DateTime(2026, 9, 15), 2, DefaultGroup).Name);
        Assert.Equal("Bayram", CancellationPolicyResolver.Resolve(seasons, new DateTime(2026, 7, 5), 2, DefaultGroup).Name);
        Assert.Equal(CancellationPolicyResolver.DefaultPolicyName,
            CancellationPolicyResolver.Resolve(seasons, new DateTime(2026, 9, 16), 2, DefaultGroup).Name);
    }

    [Fact]
    public void Without_a_season_the_default_terms_apply()
    {
        var outcome = CancellationPolicyResolver.Resolve(
            [], new DateTime(2026, 7, 30), 2, DefaultGroup,
            defaultFreeCancellationDays: 14, defaultPrepaymentNights: 2);

        Assert.Equal(CancellationPolicyResolver.DefaultPolicyName, outcome.Name);
        Assert.Equal(2, outcome.PrepaymentNights);
        Assert.Equal(new DateTime(2026, 7, 16), outcome.FreeCancellationUntil);
        Assert.Null(outcome.SeasonId);
    }

    [Fact]
    public void Group_threshold_overrides_season_but_keeps_its_prepayment()
    {
        var seasons = new[] { Season(1, "Yüksek Sezon", "2026-06-15", "2026-09-15", 30, 3) };

        var solo = CancellationPolicyResolver.Resolve(seasons, new DateTime(2026, 7, 10), 10, DefaultGroup);
        var group = CancellationPolicyResolver.Resolve(seasons, new DateTime(2026, 7, 10), 11, DefaultGroup);
        var disabled = CancellationPolicyResolver.Resolve(seasons, new DateTime(2026, 7, 10), 50, DefaultGroup with { Threshold = 0 });

        Assert.False(solo.IsGroup);
        Assert.True(group.IsGroup);
        Assert.Equal((CancellationPolicyResolver.GroupPolicyName, 21, 3), (group.Name, group.FreeCancellationDays, group.PrepaymentNights));
        Assert.False(disabled.IsGroup);
    }

    [Fact]
    public void Zero_days_means_free_until_check_in_and_late_bookings_get_no_free_cancellation()
    {
        var untilCheckIn = CancellationPolicyResolver.Resolve(
            [], new DateTime(2026, 7, 30), 2, DefaultGroup, defaultFreeCancellationDays: 0);
        Assert.Equal(new DateTime(2026, 7, 30), untilCheckIn.FreeCancellationUntil);
        Assert.False(untilCheckIn.FreeCancellationAlreadyPassed(new DateTime(2026, 7, 20)));

        var today = new DateTime(2026, 7, 1);
        var late = CancellationPolicyResolver.Resolve([], today.AddDays(5), 2, DefaultGroup, defaultFreeCancellationDays: 14);
        Assert.True(late.FreeCancellationAlreadyPassed(today));
    }

    [Theory]
    [InlineData(3, 5, 3)]
    [InlineData(3, 2, 2)]
    [InlineData(0, 5, 0)]
    [InlineData(3, 0, 0)]
    public void Prepayment_nights_never_exceed_the_stay(int nights, int totalNights, int expected) =>
        Assert.Equal(expected, CancellationPolicyResolver.EffectivePrepaymentNights(nights, totalNights));

    [Fact]
    public void Settings_fall_back_to_heritage_defaults_and_note_falls_back_to_turkish()
    {
        var empty = new Dictionary<string, string?>();
        Assert.Equal(14, CancellationPolicySettings.DefaultFreeDays(empty));
        Assert.Equal(1, CancellationPolicySettings.DefaultPrepaymentNights(empty));
        Assert.Equal(11, CancellationPolicySettings.Group(empty).Threshold);

        var notes = new Dictionary<string, string?>
        {
            [CancellationPolicySettings.ExtraNoteKey] = "Türkçe not",
            [CancellationPolicySettings.ExtraNoteKeyFor("en")] = "English note",
            [CancellationPolicySettings.DefaultFreeDaysKey] = "-3"
        };
        Assert.Equal("English note", CancellationPolicySettings.ExtraNote(notes, "en"));
        Assert.Equal("Türkçe not", CancellationPolicySettings.ExtraNote(notes, "ar"));
        Assert.Equal(14, CancellationPolicySettings.DefaultFreeDays(notes)); // negatif değer okunmaz
    }

    [Fact]
    public void Arabic_display_culture_uses_gregorian_calendar()
    {
        var text = new DateTime(2026, 10, 8).ToString("d MMMM yyyy", DisplayCulture.For("ar"));
        Assert.Contains("2026", text);
        Assert.DoesNotContain("1448", text);
    }

    // ===== SERVİS + DONDURMA (bellek içi, tek otel) =====

    [Fact]
    public async Task Service_translates_season_name_and_prices_prepayment_from_first_nights()
    {
        await using var db = Db(Memory());
        await SeedLanguagesAsync(db);
        var roomId = await RoomAsync(db, basePrice: 1000);
        var checkIn = DateTime.Today.AddDays(60);
        db.RoomPricings.Add(new RoomPricing { RoomId = roomId, StartDate = checkIn, EndDate = checkIn, Price = 1500 });
        await db.SaveChangesAsync();

        var created = await Service(db).CreateAsync(new CancellationPolicyDto
        {
            Name = "Düşük Sezon", StartDate = checkIn.AddDays(-5), EndDate = checkIn.AddDays(5),
            FreeCancellationDays = 7, PrepaymentNights = 2, Note = "Türkçe not", IsActive = true,
            Translations =
            [
                new() { LangCode = "en", Name = "Low Season", Note = "English note" },
                new() { LangCode = "ar", Name = "  " },          // boş → satır yok
                new() { LangCode = "xx", Name = "Uydurma" }      // bilinmeyen dil yok sayılır
            ]
        });
        Assert.True(created.Success, created.Error);
        Assert.Equal(1, await db.CancellationPolicyTranslations.CountAsync());

        var en = await Service(db, lang: "en").ResolveAsync(checkIn, 2, checkIn.AddDays(4), roomId);
        Assert.Equal("Düşük Sezon", en.PolicyName);     // kayda Türkçe ad gider
        Assert.Equal("Low Season", en.DisplayName);
        Assert.Equal("English note", en.SeasonNote);
        Assert.Equal(2, en.EffectivePrepaymentNights);
        Assert.Equal(1500 + 1000, en.PrepaymentAmount); // ilk iki gecenin gerçek fiyatı (ortalama değil)

        var ar = await Service(db, lang: "ar").ResolveAsync(checkIn, 2);
        Assert.Equal("policy.name_season", ar.DisplayName); // çevrilmemiş ad → genel etiket
        Assert.Equal("Türkçe not", ar.SeasonNote);
        Assert.Null(ar.PrepaymentAmount);                   // oda/çıkış yoksa tutar yok

        var text = Service(db).BuildSummaryText(en);
        Assert.StartsWith("Low Season: policy.free_until", text);
        Assert.Contains("policy.prepayment_amount", text);
        Assert.Contains("policy.noshow", text);
        Assert.DoesNotContain("\r", text);
    }

    [Fact]
    public async Task Invalid_season_is_rejected_and_general_settings_are_clamped()
    {
        await using var db = Db(Memory());
        var service = Service(db);
        var invalid = await service.CreateAsync(new CancellationPolicyDto
        {
            Name = "Ters", StartDate = new DateTime(2030, 9, 1), EndDate = new DateTime(2030, 8, 1)
        });
        Assert.False(invalid.Success);
        Assert.Equal(0, await db.CancellationPolicies.CountAsync());

        var settings = new Dictionary<string, string?>();
        await Service(db, settings).SaveGeneralAsync(new CancellationPolicyGeneralDto
        {
            DefaultFreeDays = 999, DefaultPrepaymentNights = -4, GroupThreshold = 5, NoShowMaxNights = 40,
            ExtraNote = "  Not  "
        });
        Assert.Equal("365", settings[CancellationPolicySettings.DefaultFreeDaysKey]);
        Assert.Equal("0", settings[CancellationPolicySettings.DefaultPrepaymentNightsKey]);
        Assert.Equal("30", settings[CancellationPolicySettings.NoShowMaxNightsKey]);
        Assert.Equal("Not", settings[CancellationPolicySettings.ExtraNoteKey]);
    }

    [Fact]
    public async Task Website_booking_freezes_policy_and_later_season_changes_do_not_touch_it()
    {
        await using var db = Db(Memory());
        await SeedLanguagesAsync(db);
        var roomId = await RoomAsync(db, basePrice: 1000);
        var checkIn = DateTime.Today.AddDays(40);
        var policies = Service(db);
        Assert.True((await policies.CreateAsync(new CancellationPolicyDto
        {
            Name = "Yaz", StartDate = checkIn.AddDays(-10), EndDate = checkIn.AddDays(10),
            FreeCancellationDays = 30, PrepaymentNights = 1, IsActive = true
        })).Success);

        var reservations = Website(db, policies);
        var (ok, error, id) = await reservations.CreateReservationAsync(new ReservationCreateDto
        {
            RoomId = roomId, CheckInDate = checkIn, CheckOutDate = checkIn.AddDays(3),
            GuestName = "Misafir", GuestPhone = "5551112233", GuestCount = 2
        });
        Assert.True(ok, error);

        var saved = await db.Reservations.AsNoTracking().SingleAsync(r => r.Id == id);
        Assert.Equal("Yaz", saved.CancellationPolicyName);
        Assert.Equal(checkIn.AddDays(-30), saved.FreeCancellationUntil);
        Assert.Equal(1, saved.PrepaymentNights);
        Assert.Equal(1000, saved.PrepaymentAmount);
        Assert.StartsWith("Yaz: ", saved.CancellationPolicyText);

        // Sezon silinse de kayıt değişmez; onay sayfası donmuş metni gösterir.
        var season = await db.CancellationPolicies.SingleAsync();
        Assert.True(await policies.DeleteAsync(season.Id));
        var confirmation = (await reservations.GetConfirmationAsync(id!.Value))!;
        Assert.Equal("Yaz", confirmation.CancellationPolicyName);
        Assert.Equal(saved.CancellationPolicyText, confirmation.CancellationPolicyText);

        // Panelden (IsAdminOverride) girilen kayıtta koşul çözülmez.
        var (adminOk, adminError, adminId) = await reservations.CreateReservationAsync(new ReservationCreateDto
        {
            RoomId = roomId, CheckInDate = checkIn.AddDays(5), CheckOutDate = checkIn.AddDays(6),
            GuestName = "Telefon", GuestCount = 1, IsAdminOverride = true
        });
        Assert.True(adminOk, adminError);
        var admin = await db.Reservations.AsNoTracking().SingleAsync(r => r.Id == adminId);
        Assert.Null(admin.CancellationPolicyName);
        Assert.Null(admin.CancellationPolicyText);
    }

    // ===== İKİ OTEL (PostgreSQL) =====

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Seasons_translations_and_general_settings_are_tenant_scoped()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using var hotelA = new ApplicationDbContext(options, new TestTenant(a));
        try
        {
            await hotelA.Database.MigrateAsync();
            hotelA.Tenants.AddRange(new Tenant { Id = a, Slug = "hotel-a", Name = "A" },
                new Tenant { Id = b, Slug = "hotel-b", Name = "B" });
            hotelA.Languages.AddRange(
                new Language { Code = "tr", Name = "Türkçe", NativeName = "Türkçe", IsDefault = true, IsActive = true },
                new Language { Code = "en", Name = "English", NativeName = "English", IsActive = true });
            await hotelA.SaveChangesAsync();

            var checkIn = DateTime.Today.AddDays(90);
            var created = await Service(hotelA).CreateAsync(new CancellationPolicyDto
            {
                Name = "A Sezonu", StartDate = checkIn.AddDays(-3), EndDate = checkIn.AddDays(3),
                FreeCancellationDays = 45, PrepaymentNights = 2, IsActive = true,
                Translations = [new() { LangCode = "en", Name = "A Season" }]
            });
            Assert.True(created.Success, created.Error);
            var seasonId = (await hotelA.CancellationPolicies.SingleAsync()).Id;
            Assert.Equal("A Season", (await Service(hotelA, lang: "en").ResolveAsync(checkIn, 2)).DisplayName);

            // B oteli A'nın sezonunu ve çevirisini göremez, güncelleyemez, silemez; kendi varsayılanına düşer.
            await using var hotelB = new ApplicationDbContext(options, new TestTenant(b));
            var serviceB = Service(hotelB);
            Assert.Empty(await serviceB.GetAllAsync());
            Assert.Null(await serviceB.GetByIdAsync(seasonId));
            Assert.False((await serviceB.UpdateAsync(new CancellationPolicyDto
            {
                Id = seasonId, Name = "Ele geçir", StartDate = checkIn, EndDate = checkIn
            })).Success);
            Assert.False(await serviceB.DeleteAsync(seasonId));
            Assert.Equal(0, await hotelB.CancellationPolicyTranslations.CountAsync());
            var resolvedB = await serviceB.ResolveAsync(checkIn, 2);
            Assert.Equal(CancellationPolicyResolver.DefaultPolicyName, resolvedB.PolicyName);
            Assert.Equal("A Sezonu", (await hotelA.CancellationPolicies.SingleAsync()).Name);
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException("Invalid test database target.");
            await hotelA.Database.EnsureDeletedAsync();
        }
    }

    // ===== YARDIMCILAR =====

    private static DbContextOptions<ApplicationDbContext> Memory() => new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning)).Options;

    private static ApplicationDbContext Db(DbContextOptions<ApplicationDbContext> options) => new(options, SingleTenantCompatibility.CreateContext());

    private static TenantMemoryCache Cache() => new(new MemoryCache(new MemoryCacheOptions()), SingleTenantCompatibility.CreateContext());

    private static async Task SeedLanguagesAsync(ApplicationDbContext db)
    {
        db.Languages.AddRange(
            new Language { Code = "tr", Name = "Türkçe", NativeName = "Türkçe", IsActive = true, IsDefault = true, DisplayOrder = 1 },
            new Language { Code = "en", Name = "English", NativeName = "English", IsActive = true, DisplayOrder = 2 },
            new Language { Code = "ar", Name = "Arabic", NativeName = "العربية", IsActive = true, DisplayOrder = 3 });
        await db.SaveChangesAsync();
    }

    private static async Task<int> RoomAsync(ApplicationDbContext db, decimal basePrice)
    {
        var room = new Room { Name = "Oda", RoomCode = Guid.NewGuid().ToString("N")[..8], Capacity = 4, BasePrice = basePrice, IsActive = true };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        return room.Id;
    }

    private static CancellationPolicyService Service(ApplicationDbContext db, Dictionary<string, string?>? settings = null, string lang = "tr")
    {
        var rooms = new RoomRepository(db);
        return new CancellationPolicyService(db, new FakeSettings(settings ?? []),
            new RoomPricingService(new RoomPricingRepository(db), rooms), new KeyTranslator(lang));
    }

    private static ReservationService Website(ApplicationDbContext db, ICancellationPolicyService policies)
    {
        var rooms = new RoomRepository(db);
        var cache = Cache();
        return new ReservationService(new ReservationRepository(db), rooms, new RoomPricingService(new RoomPricingRepository(db), rooms),
            new BlockedDateService(db, cache), new KeyTranslator("tr"), new ExtraServiceService(db), cache, db, policies);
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

    // Çeviri anahtarını olduğu gibi döner: metinde hangi parçaların basıldığı anahtardan okunur.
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
