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

// 22.11.2026 — fiyat sadeleştirme 2. aşama, "Fiyatı dene": sonuç misafir sitesinin teklifiyle (ReservationService.QuoteAsync,
// RoomController.StayQuote'un isteği) birebir aynı; kırılım aynı hesabın ara değerleri (RoomPricingService.CalculateBreakdownAsync,
// misafir oda bedelinin toplamı bu kırılımdır). Senaryolar: sezon var/yok, ekstra kişi, kahvaltı, plan yüzdesi, kapalı gün,
// kalış kuralı. Önizleme hiçbir şey yazmaz.
public sealed class PriceCheckTests
{
    private static readonly DateTime In = DateTime.Today.AddDays(20);

    private sealed record Hotel(ApplicationDbContext Db, ReservationService Reservations, RoomPricingService Pricing, RatePlanService Plans,
        PriceCheckService Check, List<PricingTarget> Targets, int TypeId, int Room1, int Room2, int Free);

    private static async Task<Hotel> SeedAsync()
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase("price-check-" + Guid.NewGuid())
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning)).Options,
            SingleTenantCompatibility.CreateContext());
        var type = new RoomType { Name = "Bungalov", Capacity = 4, BaseGuestCount = 2, BasePrice = 1000, ExtraGuestPrice = 200 };
        db.RoomTypes.Add(type);
        await db.SaveChangesAsync();
        var r1 = new Room { RoomCode = "101", Name = "Çınar", Capacity = 4, BaseGuestCount = 2, BasePrice = 1000, ExtraGuestPrice = 200, RoomTypeId = type.Id, IsActive = true };
        var r2 = new Room { RoomCode = "102", Name = "Meşe", Capacity = 4, BaseGuestCount = 2, BasePrice = 1000, ExtraGuestPrice = 200, RoomTypeId = type.Id, IsActive = true };
        var free = new Room { RoomCode = "201", Name = "Defne", Capacity = 3, BaseGuestCount = 2, BasePrice = 900, ExtraGuestPrice = 0,
            PriceIncludesBreakfast = true, BreakfastPricePerPersonPerNight = 50, IsActive = true };
        db.Rooms.AddRange(r1, r2, free);
        await db.SaveChangesAsync();

        var rooms = new RoomRepository(db);
        var pricing = new RoomPricingService(new RoomPricingRepository(db), rooms);
        var translator = new KeyTranslator();
        var plans = new RatePlanService(db, translator);
        var cache = new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), SingleTenantCompatibility.CreateContext());
        var reservations = new ReservationService(new ReservationRepository(db), rooms, pricing, new BlockedDateService(db, cache), translator,
            new ExtraServiceService(db), cache, db, ratePlans: plans);
        var targets = PricingTargets.Build(await new RoomService(rooms, db, null!).GetAllActiveRoomsAsync());
        return new(db, reservations, pricing, plans, new PriceCheckService(reservations, pricing), targets, type.Id, r1.Id, r2.Id, free.Id);
    }

    // Misafir oda sayfasının isteği (RoomController.QuoteStayAsync): Direct, çocuksuz, plan isteğe bağlı.
    private static Task<BookingQuoteDto> GuestAsync(Hotel h, int room, int nights, int adults, int? plan = null) =>
        h.Reservations.QuoteAsync([new ReservationCreateDto
        {
            RoomId = room, CheckInDate = In, CheckOutDate = In.AddDays(nights), GuestCount = adults, ChildCount = 0, ChildAges = [],
            RatePlanId = plan, Source = ReservationSources.Direct
        }]);

    private static async Task<PriceCheckResult> CheckAsync(Hotel h, string target, int nights, int adults, int? plan = null) =>
        await h.Check.CheckAsync(new PriceCheckRequest(target, In, nights, adults, plan), h.Targets, await h.Plans.GetActiveAsync());

    private static async Task<int> PlanAsync(Hotel h, string name, decimal percent, bool nonRefundable = false, BoardType? board = null)
    {
        var plan = new RatePlan { Name = name, AdjustmentPercent = percent, NonRefundable = nonRefundable, BoardType = board, IsActive = true };
        h.Db.RatePlans.Add(plan);
        await h.Db.SaveChangesAsync();
        return plan.Id;
    }

    [Fact]
    public async Task WithoutSeasonTheResultIsTheBasePriceAndEqualsTheGuestQuote()
    {
        var h = await SeedAsync();
        var result = await CheckAsync(h, "t" + h.TypeId, 2, 2);
        var guest = await GuestAsync(h, h.Room1, 2, 2);

        Assert.True(result.Success, result.Error);
        Assert.Equal(guest.Total, result.Total);
        Assert.Equal(2000m, result.Total);
        Assert.Equal(h.Room1, result.Breakdown!.RoomId);                    // tipin ilk odası (oda koduna göre)
        var line = Assert.Single(result.NightLines);
        Assert.Equal((2, 1000m, false), (line.Nights, line.Price, line.IsSeason));
        Assert.Equal((0, 0m), (result.Breakdown.ExtraGuests, result.Breakdown.ExtraGuestTotal));
        Assert.Null(result.PlanName);
        Assert.Equal(0m, result.PlanDifference);
        Assert.Equal(1000m, result.PerNight);
        Assert.Equal("Kahvaltı yok", result.MealText);
    }

    [Fact]
    public async Task SeasonNightAndExtraGuestAreItemisedAndTheTotalEqualsTheGuestQuote()
    {
        var h = await SeedAsync();
        h.Db.RoomPricings.Add(new RoomPricing { RoomId = h.Room1, StartDate = In.AddDays(1), EndDate = In.AddDays(1), Price = 1500, SeasonName = "Bayram" });
        await h.Db.SaveChangesAsync();

        var result = await CheckAsync(h, "t" + h.TypeId, 3, 3);
        var guest = await GuestAsync(h, h.Room1, 3, 3);

        Assert.True(result.Success, result.Error);
        Assert.Equal(guest.Total, result.Total);
        Assert.Equal(1000m + 1500m + 1000m + 3 * 200m, result.Total);
        Assert.Equal(new[] { (1, 1000m, false, (string?)null), (1, 1500m, true, "Bayram"), (1, 1000m, false, null) },
            result.NightLines.Select(l => (l.Nights, l.Price, l.IsSeason, l.SeasonName)));
        Assert.Equal((1, 200m, 600m), (result.Breakdown!.ExtraGuests, result.Breakdown.ExtraGuestPrice, result.Breakdown.ExtraGuestTotal));
        Assert.Equal(result.Breakdown.Total, await h.Pricing.CalculateTotalPriceAsync(h.Room1, In, In.AddDays(3), 3));
        Assert.Equal(1366.67m, result.PerNight);
    }

    [Fact]
    public async Task RatePlanPercentAndBreakfastFollowTheGuestQuote()
    {
        var h = await SeedAsync();
        var nonRefundable = await PlanAsync(h, "İade edilmez", -10, nonRefundable: true);
        var breakfast = await PlanAsync(h, "Kahvaltılı", 15, board: BoardType.BedAndBreakfast);

        var nr = await CheckAsync(h, "t" + h.TypeId, 2, 2, nonRefundable);
        Assert.True(nr.Success, nr.Error);
        Assert.Equal((await GuestAsync(h, h.Room1, 2, 2, nonRefundable)).Total, nr.Total);
        Assert.Equal(("İade edilmez", -10m, -200m, 1800m), (nr.PlanName, nr.PlanPercent, nr.PlanDifference, nr.Total));
        Assert.Equal(nr.Breakdown!.Total + nr.PlanDifference, nr.Total);

        var bb = await CheckAsync(h, "t" + h.TypeId, 2, 2, breakfast);
        Assert.Equal((await GuestAsync(h, h.Room1, 2, 2, breakfast)).Total, bb.Total);
        Assert.Equal(("Kahvaltı dahil", 300m, 2300m), (bb.MealText, bb.PlanDifference, bb.Total));

        // Tipsiz oda kahvaltı dahil: Standart'ta kahvaltı dahil; kahvaltı ücreti (kişi/gece) misafir fiyatına eklenmez.
        var free = await CheckAsync(h, "r" + h.Free, 2, 3);
        Assert.True(free.Success, free.Error);
        Assert.Equal((await GuestAsync(h, h.Free, 2, 3)).Total, free.Total);
        Assert.Equal(("Kahvaltı dahil", 1800m), (free.MealText, free.Total));
        Assert.Equal((1, 0m), (free.Breakdown!.ExtraGuests, free.Breakdown.ExtraGuestTotal));

        // Aynı öğünü pahalıya satan plan kahvaltı dahil odada misafire sunulmaz: misafirin göreceği neden.
        var hidden = await CheckAsync(h, "r" + h.Free, 2, 2, breakfast);
        Assert.False(hidden.Success);
        Assert.Equal((await GuestAsync(h, h.Free, 2, 2, breakfast)).Error, hidden.Error);
    }

    [Fact]
    public async Task ClosedDaysAndStayRulesShowTheGuestReasonAndATypeUsesItsFirstOpenRoom()
    {
        var h = await SeedAsync();
        // Tipin ilk odası kapalı: ikinci odası hesaplanır (misafir sitesi tipten müsait odayı satar).
        h.Db.BlockedDates.Add(new BlockedDate { RoomId = h.Room1, StartDate = In, EndDate = In.AddDays(1), Source = "Manual" });
        await h.Db.SaveChangesAsync();
        var typed = await CheckAsync(h, "t" + h.TypeId, 1, 2);
        Assert.True(typed.Success, typed.Error);
        Assert.Equal(h.Room2, typed.Breakdown!.RoomId);

        // Tipsiz oda kapalı gün: misafirin gördüğü neden.
        h.Db.BlockedDates.Add(new BlockedDate { RoomId = h.Free, StartDate = In, EndDate = In.AddDays(1), Source = "Manual" });
        await h.Db.SaveChangesAsync();
        var closed = await CheckAsync(h, "r" + h.Free, 1, 2);
        Assert.False(closed.Success);
        Assert.Equal((await GuestAsync(h, h.Free, 1, 2)).Error, closed.Error);
        Assert.Equal("Seçilen tarihler için bu oda müsait değildir.", closed.Error);

        // Kalış kuralı (en az gece) da misafirin metniyle; kapasite aşımı da.
        h.Db.StayRestrictions.Add(new StayRestriction { RoomId = h.Room2, StartDate = In, EndDate = In.AddDays(5), MinNights = 3 });
        await h.Db.SaveChangesAsync();
        var minStay = await CheckAsync(h, "t" + h.TypeId, 1, 2);
        Assert.False(minStay.Success);
        Assert.Equal((await GuestAsync(h, h.Room1, 1, 2)).Error, minStay.Error);    // ilk odanın nedeni
        var tooMany = await CheckAsync(h, "r" + h.Free, 1, 5);
        Assert.Equal("Bu oda maksimum 3 kişiliktir.", tooMany.Error);

        // Geçersiz istek: hedef yok, gece sınırı.
        Assert.Equal("Oda tipi ya da oda seçin.", (await CheckAsync(h, "t999", 1, 2)).Error);
        Assert.Equal($"Gece sayısı 1 ile {PriceCheckService.MaxNights} arasında olmalı.", (await CheckAsync(h, "r" + h.Free, 0, 2)).Error);
    }

    [Fact]
    public async Task PreviewWritesNothing()
    {
        var h = await SeedAsync();
        var plan = await PlanAsync(h, "İade edilmez", -10, nonRefundable: true);
        h.Db.ChangeTracker.Clear();
        var counts = (await h.Db.Reservations.CountAsync(), await h.Db.RoomPricings.CountAsync(), await h.Db.BlockedDates.CountAsync());
        var saves = 0;
        h.Db.SavingChanges += (_, _) => saves++;

        foreach (var target in h.Targets)
            Assert.True((await CheckAsync(h, target.Key, 2, 2, target.IsType ? plan : null)).Success);

        Assert.Equal(0, saves);
        Assert.DoesNotContain(h.Db.ChangeTracker.Entries(), e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted);
        Assert.Equal(counts, (await h.Db.Reservations.CountAsync(), await h.Db.RoomPricings.CountAsync(), await h.Db.BlockedDates.CountAsync()));
    }

    [Fact]
    public void PricingViewHasNoInlineStyleScriptOrHandlersAndFormatsMoneyWithN2()
    {
        var view = File.ReadAllText(Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web", "Views", "Admin", "Prices", "_PriceCheck.cshtml"));
        Assert.DoesNotMatch(new System.Text.RegularExpressions.Regex(@"\sstyle\s*=|\son[a-z]+\s*=|<script(?![^>]*\bsrc=)|<style",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase), view);
        Assert.Contains("string Tl(decimal value) => MoneyFormat.N2(value) + \" ₺\";", view);
        Assert.Contains("action=\"/Admin/Prices#dene\"", view);
        Assert.Contains("Hiçbir şey kaydedilmez.", view);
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
}
