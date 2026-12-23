using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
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

// Heritage fiyat planları. Korunan kurallar:
//   • Plan tutarı Standart'tan yüzdeyle; oda bedeli ve çocuk ücreti ayrı yuvarlanır, ek hizmetler etkilenmez.
//   • Plan adı ve iade edilmez bilgisi rezervasyon anında DONDURULUR; plan silinse de kayıt değişmez.
//   • İade edilmezde ücretsiz iptal yok, ön ödeme konaklamanın tamamı; diğer planlarda sezon koşulu + plan yüzdesi.
//   • Panelde de açık seçim uygulanır; pasif/başka otelin planı sessizce Standart'a düşmez, reddedilir.
public sealed class RatePlanTests
{
    // ===== FİYAT (saf) =====

    [Theory]
    [InlineData(1000, -10, 900)]
    [InlineData(1000, 15, 1150)]
    [InlineData(333, -10, 300)]   // 299.7 → 300
    [InlineData(1005, -10, 905)]  // 904.5 → 905 (AwayFromZero)
    [InlineData(1000, 0, 1000)]
    [InlineData(0, -10, 0)]
    public void Percent_is_applied_and_rounded_to_whole_lira(decimal amount, decimal percent, decimal expected) =>
        Assert.Equal(expected, RatePlanPricing.Apply(amount, percent));

    [Fact]
    public void Room_total_and_child_fee_are_rounded_separately()
    {
        Assert.Equal(300 + 45, RatePlanPricing.Stay(333, 50, -10));
        Assert.True(RatePlanPricing.IsValidPercent(-90));
        Assert.True(RatePlanPricing.IsValidPercent(100));
        Assert.False(RatePlanPricing.IsValidPercent(-91));
        Assert.False(RatePlanPricing.IsValidPercent(101));
    }

    // ===== SERVİS (bellek içi) =====

    [Fact]
    public async Task Plans_are_validated_translated_and_inactive_ones_are_not_offered()
    {
        await using var db = Db(Memory());
        await SeedLanguagesAsync(db);
        var service = Plans(db);

        Assert.False((await service.CreateAsync(new RatePlanDto { Name = "Aynı", AdjustmentPercent = 0, IsActive = true })).Success);
        Assert.False((await service.CreateAsync(new RatePlanDto { Name = "Çok", AdjustmentPercent = -95, IsActive = true })).Success);
        Assert.False((await service.CreateAsync(new RatePlanDto { Name = " ", AdjustmentPercent = -10, IsActive = true })).Success);
        Assert.Equal(0, await db.RatePlans.CountAsync());

        Assert.True((await service.CreateAsync(new RatePlanDto
        {
            Name = "İade edilmez", AdjustmentPercent = -10, NonRefundable = true, IsActive = true, SortOrder = 1,
            Translations = [new() { LangCode = "en", Name = "Non-refundable saver" }, new() { LangCode = "ar", Name = " " }]
        })).Success);
        Assert.True((await service.CreateAsync(new RatePlanDto
        {
            Name = "Esnek", AdjustmentPercent = 5, IsActive = true, SortOrder = 2
        })).Success);
        Assert.True((await service.CreateAsync(new RatePlanDto
        {
            Name = "Kapalı", AdjustmentPercent = -20, IsActive = false
        })).Success);
        Assert.Equal(1, await db.RatePlanTranslations.CountAsync());

        var tr = await service.GetActiveAsync();
        Assert.Equal(new[] { "İade edilmez", "Esnek" }, tr.Select(p => p.DisplayName));

        var en = await Plans(db, "en").GetActiveAsync();
        Assert.Equal("Non-refundable saver", en[0].DisplayName);
        Assert.Equal("İade edilmez", en[0].Name);                 // kayda varsayılan dildeki ad gider
        Assert.Equal("rateplan.generic", en[1].DisplayName);       // çevrilmemiş ad yabancı dilde görünmez

        var ar = await Plans(db, "ar").GetActiveAsync();
        Assert.Equal("rateplan.generic_non_refundable", ar[0].DisplayName);

        var inactiveId = (await db.RatePlans.SingleAsync(p => !p.IsActive)).Id;
        Assert.Null(await service.FindActiveAsync(inactiveId));
    }

    [Fact]
    public async Task Summary_text_follows_the_plan()
    {
        await using var db = Db(Memory());
        var policies = Policies(db);
        var policy = await policies.ResolveAsync(DateTime.Today.AddDays(60), 2);

        Assert.Equal(policies.BuildSummaryText(policy), policies.BuildSummaryText(policy, null));

        var flexible = new ActiveRatePlan(1, "Esnek", "Esnek", 5, false);
        var flexibleText = policies.BuildSummaryText(policy, flexible);
        Assert.StartsWith("rateplan.line\n", flexibleText);
        Assert.Contains("policy.free_until", flexibleText);

        var nonRefundable = new ActiveRatePlan(2, "İade edilmez", "İade edilmez", -10, true);
        policy.PrepaymentAmount = 2700;
        var nrText = policies.BuildSummaryText(policy, nonRefundable);
        Assert.StartsWith("İade edilmez: policy.non_refundable", nrText);
        Assert.Contains("policy.prepayment_full", nrText);
        Assert.DoesNotContain("policy.free_until", nrText);
    }

    // ===== DONDURMA =====

    [Fact]
    public async Task Discount_plan_prices_the_stay_and_scales_the_season_prepayment()
    {
        await using var db = Db(Memory());
        await SeedLanguagesAsync(db);
        var roomId = await RoomAsync(db, basePrice: 1000);
        var checkIn = DateTime.Today.AddDays(40);
        var policies = Policies(db);
        Assert.True((await policies.CreateAsync(new CancellationPolicyDto
        {
            Name = "Yaz", StartDate = checkIn.AddDays(-10), EndDate = checkIn.AddDays(10),
            FreeCancellationDays = 30, PrepaymentNights = 1, IsActive = true
        })).Success);
        var plans = Plans(db);
        Assert.True((await plans.CreateAsync(new RatePlanDto { Name = "Erken", AdjustmentPercent = -10, IsActive = true })).Success);
        var planId = (await db.RatePlans.SingleAsync()).Id;

        var (ok, error, id) = await Website(db, policies, plans).CreateReservationAsync(Booking(roomId, checkIn, planId));
        Assert.True(ok, error);

        var saved = await db.Reservations.AsNoTracking().SingleAsync(r => r.Id == id);
        Assert.Equal(2700, saved.TotalPrice);
        Assert.Equal("Erken", saved.RatePlanName);
        Assert.False(saved.NonRefundable);
        Assert.Equal("Yaz", saved.CancellationPolicyName);
        Assert.Equal(checkIn.AddDays(-30), saved.FreeCancellationUntil);
        Assert.Equal(1, saved.PrepaymentNights);
        Assert.Equal(900, saved.PrepaymentAmount);
        Assert.StartsWith("rateplan.line\nYaz: ", saved.CancellationPolicyText);
    }

    [Fact]
    public async Task Non_refundable_plan_freezes_full_prepayment_and_survives_plan_deletion()
    {
        await using var db = Db(Memory());
        await SeedLanguagesAsync(db);
        var roomId = await RoomAsync(db, basePrice: 1000);
        var checkIn = DateTime.Today.AddDays(40);
        var policies = Policies(db);
        var plans = Plans(db);
        Assert.True((await plans.CreateAsync(new RatePlanDto
        {
            Name = "İade edilmez", AdjustmentPercent = -15, NonRefundable = true, IsActive = true
        })).Success);
        var planId = (await db.RatePlans.SingleAsync()).Id;
        var reservations = Website(db, policies, plans);

        var (ok, error, id) = await reservations.CreateReservationAsync(Booking(roomId, checkIn, planId));
        Assert.True(ok, error);

        var saved = await db.Reservations.AsNoTracking().SingleAsync(r => r.Id == id);
        Assert.Equal(2550, saved.TotalPrice);
        Assert.True(saved.NonRefundable);
        Assert.Equal("İade edilmez", saved.RatePlanName);
        Assert.Equal("İade edilmez", saved.CancellationPolicyName);
        Assert.Null(saved.FreeCancellationUntil);
        Assert.Equal(3, saved.PrepaymentNights);
        Assert.Equal(2550, saved.PrepaymentAmount);
        Assert.StartsWith("İade edilmez: policy.non_refundable", saved.CancellationPolicyText);

        Assert.True(await plans.DeleteAsync(planId));
        var confirmation = (await reservations.GetConfirmationAsync(id!.Value))!;
        Assert.Equal("İade edilmez", confirmation.RatePlanName);
        Assert.True(confirmation.NonRefundable);
        Assert.Equal(2550, confirmation.TotalPrice);
    }

    [Fact]
    public async Task Unavailable_plan_is_rejected_even_for_admin_and_unplanned_admin_entries_stay_unchanged()
    {
        await using var db = Db(Memory());
        await SeedLanguagesAsync(db);
        var roomId = await RoomAsync(db, basePrice: 1000);
        var checkIn = DateTime.Today.AddDays(40);
        var plans = Plans(db);
        Assert.True((await plans.CreateAsync(new RatePlanDto { Name = "Kapalı", AdjustmentPercent = -10, IsActive = false })).Success);
        var inactiveId = (await db.RatePlans.SingleAsync()).Id;
        var reservations = Website(db, Policies(db), plans);

        var (ok, error, _) = await reservations.CreateReservationAsync(Booking(roomId, checkIn, inactiveId));
        Assert.False(ok);
        Assert.Equal("Seçilen fiyat seçeneği artık sunulmuyor. Lütfen yeniden seçin.", error);
        Assert.False((await reservations.CreateReservationAsync(Booking(roomId, checkIn, 999_999))).Success);
        Assert.Equal(0, await db.Reservations.CountAsync());

        var admin = Booking(roomId, checkIn, inactiveId);
        admin.IsAdminOverride = true;
        Assert.False((await reservations.CreateReservationAsync(admin)).Success);
        admin.RatePlanId = null;
        var (adminOk, adminError, adminId) = await reservations.CreateReservationAsync(admin);
        Assert.True(adminOk, adminError);
        var saved = await db.Reservations.AsNoTracking().SingleAsync(r => r.Id == adminId);
        Assert.Equal(3000, saved.TotalPrice);
        Assert.Null(saved.RatePlanName);
        Assert.False(saved.NonRefundable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Panel_selection_freezes_policy_and_keeps_manual_total_without_double_discount(bool nonRefundable)
    {
        await using var db = Db(Memory());
        await SeedLanguagesAsync(db);
        var roomId = await RoomAsync(db, 1000); var day = DateTime.Today.AddDays(40);
        var policies = Policies(db); var plans = Plans(db);
        Assert.True((await policies.CreateAsync(new CancellationPolicyDto { Name = "Sezon", StartDate = day.AddDays(-1),
            EndDate = day.AddDays(4), FreeCancellationDays = 7, PrepaymentNights = 1, IsActive = true })).Success);
        Assert.True((await plans.CreateAsync(new RatePlanDto { Name = "Panel plan", AdjustmentPercent = -10,
            NonRefundable = nonRefundable, IsActive = true })).Success);
        var planId = (await db.RatePlans.SingleAsync()).Id;
        var booking = Booking(roomId, day, planId); booking.IsAdminOverride = true; booking.TotalPriceOverride = 500.25m;
        var reservations = Website(db, policies, plans);
        var result = await reservations.CreateReservationAsync(booking); Assert.True(result.Success, result.Error);
        var saved = await db.Reservations.SingleAsync();
        Assert.Equal(500.25m, saved.TotalPrice); Assert.Equal(0, saved.PaidAmount);
        Assert.Equal("Panel plan", saved.RatePlanName); Assert.Equal(nonRefundable, saved.NonRefundable);
        Assert.Equal(500.25m, saved.PrepaymentAmount); Assert.Equal(nonRefundable ? 3 : 1, saved.PrepaymentNights);
        Assert.Equal(nonRefundable ? "Panel plan" : "Sezon", saved.CancellationPolicyName);
        Assert.Equal(nonRefundable ? null : day.AddDays(-7), saved.FreeCancellationUntil);
        Assert.NotNull(saved.CancellationPolicyText); Assert.Null(saved.TermsAcceptedAt); Assert.Null(saved.TaxVatRate);
        Assert.True(await plans.DeleteAsync(planId));
        var edit = (await reservations.GetForEditAsync(saved.Id))!; edit.IsAdminOverride = true; edit.RatePlanId = int.MaxValue;
        edit.Notes = "Only notes changed"; Assert.True((await reservations.UpdateReservationAsync(edit)).Success);
        var confirmation = (await reservations.GetConfirmationAsync(saved.Id))!;
        Assert.Equal("Panel plan", confirmation.RatePlanName); Assert.Equal(nonRefundable, confirmation.NonRefundable);
        Assert.Equal(500.25m, confirmation.TotalPrice); Assert.Equal(500.25m, confirmation.PrepaymentAmount);
    }

    [Fact]
    public async Task Group_booking_applies_the_same_plan_to_every_room()
    {
        await using var db = Db(Memory());
        await SeedLanguagesAsync(db);
        var first = await RoomAsync(db, basePrice: 1000);
        var second = await RoomAsync(db, basePrice: 2000);
        var checkIn = DateTime.Today.AddDays(40);
        var plans = Plans(db);
        Assert.True((await plans.CreateAsync(new RatePlanDto
        {
            Name = "İade edilmez", AdjustmentPercent = -10, NonRefundable = true, IsActive = true
        })).Success);
        var planId = (await db.RatePlans.SingleAsync()).Id;

        var rooms = new[] { Booking(first, checkIn, planId), Booking(second, checkIn, planId) };
        foreach (var room in rooms) { room.ExternalId = "GRP-TEST0001"; room.PolicyGuestCount = 4; }
        var (ok, error, ids) = await Website(db, Policies(db), plans).CreateGroupReservationAsync(rooms);
        Assert.True(ok, error);

        var saved = await db.Reservations.AsNoTracking().Where(r => ids.Contains(r.Id)).OrderBy(r => r.Id).ToListAsync();
        Assert.Equal(new decimal[] { 2700, 5400 }, saved.Select(r => r.TotalPrice));
        Assert.All(saved, r => Assert.True(r.NonRefundable));
        Assert.Equal(new decimal[] { 2700, 5400 }, saved.Select(r => r.PrepaymentAmount));
    }

    // ===== İKİ OTEL (PostgreSQL) =====

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Plans_and_translations_are_tenant_scoped()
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

            Assert.True((await Plans(hotelA).CreateAsync(new RatePlanDto
            {
                Name = "A İade edilmez", AdjustmentPercent = -10, NonRefundable = true, IsActive = true,
                Translations = [new() { LangCode = "en", Name = "A Saver" }]
            })).Success);
            var planId = (await hotelA.RatePlans.SingleAsync()).Id;
            Assert.Equal("A Saver", (await Plans(hotelA, "en").GetActiveAsync()).Single().DisplayName);

            // B oteli A'nın planını göremez, güncelleyemez, silemez ve rezervasyonda kullanamaz.
            await using var hotelB = new ApplicationDbContext(options, new TestTenant(b));
            var plansB = Plans(hotelB);
            Assert.Empty(await plansB.GetAllAsync());
            Assert.Empty(await plansB.GetActiveAsync());
            Assert.Null(await plansB.FindActiveAsync(planId));
            Assert.False((await plansB.UpdateAsync(new RatePlanDto { Id = planId, Name = "Ele geçir", AdjustmentPercent = -50, IsActive = true })).Success);
            Assert.False(await plansB.DeleteAsync(planId));
            Assert.Equal(0, await hotelB.RatePlanTranslations.CountAsync());

            var roomB = await RoomAsync(hotelB, basePrice: 1000);
            var (ok, _, _) = await Website(hotelB, Policies(hotelB), plansB, b)
                .CreateReservationAsync(Booking(roomB, DateTime.Today.AddDays(30), planId));
            Assert.False(ok);
            Assert.Equal("A İade edilmez", (await hotelA.RatePlans.SingleAsync()).Name);
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException("Invalid test database target.");
            await hotelA.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task Selling_on_channels_is_opt_in_and_saved_with_the_plan()
    {
        await using var db = Db(Memory());
        await SeedLanguagesAsync(db);
        var service = Plans(db);
        Assert.True((await service.CreateAsync(new RatePlanDto { Name = "Kahvaltı Dahil", AdjustmentPercent = 10, IsActive = true })).Success);
        var plan = Assert.Single(await service.GetAllAsync());
        Assert.False(plan.SellOnChannels);   // varsayılan: OTA'da satılmaz

        plan.SellOnChannels = true;
        Assert.True((await service.UpdateAsync(plan)).Success);
        Assert.True(Assert.Single(await service.GetAllAsync()).SellOnChannels);
        Assert.True((await db.RatePlans.AsNoTracking().SingleAsync()).SellOnChannels);

        // Formda işaret gönderilmezse (kutu boş) kaldırılır.
        plan.SellOnChannels = false;
        Assert.True((await service.UpdateAsync(plan)).Success);
        Assert.False((await db.RatePlans.AsNoTracking().SingleAsync()).SellOnChannels);
    }

    // ===== YARDIMCILAR =====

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

    private static async Task<int> RoomAsync(ApplicationDbContext db, decimal basePrice)
    {
        var room = new Room { Name = "Oda", RoomCode = Guid.NewGuid().ToString("N")[..8], Capacity = 4, BasePrice = basePrice, IsActive = true };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        return room.Id;
    }

    private static RatePlanService Plans(ApplicationDbContext db, string lang = "tr") => new(db, new KeyTranslator(lang));

    private static CancellationPolicyService Policies(ApplicationDbContext db)
    {
        var rooms = new RoomRepository(db);
        return new CancellationPolicyService(db, new FakeSettings([]),
            new RoomPricingService(new RoomPricingRepository(db), rooms), new KeyTranslator("tr"));
    }

    private static ReservationService Website(ApplicationDbContext db, ICancellationPolicyService policies,
        IRatePlanService plans, Guid? tenant = null)
    {
        var rooms = new RoomRepository(db);
        var cache = new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()),
            tenant is Guid id ? new TestTenant(id) : SingleTenantCompatibility.CreateContext());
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
