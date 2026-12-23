using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class AgencyBoardTests
{
    private static readonly DateTime Day = DateTime.Today.AddDays(30);
    private sealed record Scope(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "synthetic", "Synthetic");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
    private static ApplicationDbContext Db(DbContextOptions<ApplicationDbContext> options, Guid tenant) => new(options, new Scope(tenant));
    private static DbContextOptions<ApplicationDbContext> Memory() => new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options;
    private static AgencyService Service(ApplicationDbContext db) => new(db,
        NotificationDeliveryTests.Stub.For<IBlockedDateService>(_ => Task.FromResult(false)));
    private static async Task<(Agency Agency, Room Room, RatePlan Plan)> Seed(ApplicationDbContext db, bool included = false)
    {
        var agency = new Agency { Name = "Synthetic agency", IsActive = true };
        var room = new Room { Name = "Synthetic room", RoomCode = "101", Capacity = 4, MaxChildren = 2,
            BaseGuestCount = 2, BasePrice = 1200, IsActive = true, PriceIncludesBreakfast = included, BreakfastPricePerPersonPerNight = 999 };
        var plan = new RatePlan { Name = "Kahvaltılı", BoardType = BoardType.BedAndBreakfast, AdjustmentPercent = 20, SortOrder = 2 };
        db.AddRange(agency, room, plan); await db.SaveChangesAsync();
        db.AgencyRoomPrices.Add(new() { AgencyId = agency.Id, RoomId = room.Id, PricePerNight = 1000 });
        await db.SaveChangesAsync(); return (agency, room, plan);
    }
    private static AgencyReservationCreateDto Booking(int room, int? plan) => new() { RoomId = room, RatePlanId = plan,
        CheckInDate = Day, CheckOutDate = Day.AddDays(3), GuestName = "Synthetic guest", GuestCount = 2 };

    [Theory]
    [InlineData(false, false, 3000)]
    [InlineData(false, true, 3600)]
    [InlineData(true, false, 3000)]
    public async Task QuoteAndCreateUseAgencyNightlyAndPlanWithoutTheRetiredFee(bool included, bool choosePlan, int expected)
    {
        await using var db = Db(Memory(), Guid.NewGuid()); var (agency, room, plan) = await Seed(db, included);
        var service = Service(db); var input = Booking(room.Id, choosePlan ? plan.Id : null);
        var quote = await service.CalculatePriceAsync(agency.Id, room.Id, Day, Day.AddDays(3), 2, input.RatePlanId);
        Assert.True(quote.Success, quote.Error); Assert.Equal(expected, quote.Total);
        Assert.Equal(included ? new int?[] { null } : new int?[] { null, plan.Id }, quote.Options.Select(o => o.RatePlanId));
        var saved = await service.CreateReservationAsync(agency.Id, input, null, null); Assert.True(saved.Success, saved.Error);
        var row = await db.Reservations.SingleAsync(); Assert.Equal(expected, row.TotalPrice);
        Assert.Equal(choosePlan ? plan.Name : null, row.RatePlanName);
        Assert.Equal(choosePlan || included ? BoardType.BedAndBreakfast : BoardType.RoomOnly, row.BoardType);
        Assert.Equal(choosePlan || included, row.BreakfastIncluded);
        Assert.False(row.NonRefundable); Assert.Null(row.CancellationPolicyName); Assert.Equal(0m, row.PrepaymentAmount); Assert.Null(row.TaxVatRate);
        room.BreakfastPricePerPersonPerNight = 0; await db.SaveChangesAsync();
        Assert.Equal(expected, (await service.CalculatePriceAsync(agency.Id, room.Id, Day, Day.AddDays(3), 2, input.RatePlanId)).Total);
    }

    [Theory]
    [InlineData("inactive-plan")]
    [InlineData("nonrefundable")]
    [InlineData("hidden")]
    [InlineData("foreign")]
    [InlineData("missing")]
    [InlineData("inactive-agency")]
    public async Task InvalidPlanOrAgencyCannotQuoteCreateOrUpdate(string failure)
    {
        var options = Memory(); var tenant = Guid.NewGuid(); await using var db = Db(options, tenant);
        var (agency, room, plan) = await Seed(db); var service = Service(db);
        var original = await service.CreateReservationAsync(agency.Id, Booking(room.Id, null), null, null); Assert.True(original.Success);
        int? id = plan.Id;
        if (failure == "inactive-plan") plan.IsActive = false;
        if (failure == "nonrefundable") plan.NonRefundable = true;
        if (failure == "hidden") plan.BoardType = BoardType.RoomOnly;
        if (failure == "missing") id = int.MaxValue;
        if (failure == "inactive-agency") agency.IsActive = false;
        if (failure == "foreign") { await using var other = Db(options, Guid.NewGuid()); id = (await Seed(other)).Plan.Id; }
        await db.SaveChangesAsync();
        var quote = await service.CalculatePriceAsync(agency.Id, room.Id, Day, Day.AddDays(3), 2, id);
        Assert.False(quote.Success); Assert.NotEmpty(quote.Error!);
        var input = Booking(room.Id, id); input.CheckInDate = Day.AddDays(5); input.CheckOutDate = Day.AddDays(8);
        Assert.False((await service.CreateReservationAsync(agency.Id, input, null, null)).Success);
        Assert.False((await service.UpdateReservationAsync(agency.Id, original.ReservationId!.Value, new() { RoomId = room.Id,
            CheckInDate = Day, CheckOutDate = Day.AddDays(3), GuestCount = 2, GuestName = "Changed", RatePlanId = id })).Success);
        var row = await db.Reservations.SingleAsync(); Assert.Equal(3000, row.TotalPrice); Assert.Equal("Synthetic guest", row.GuestName);
    }

    [Fact]
    public async Task FallbackRoundingOrderAndChildrenRemainTheAgencyRules()
    {
        await using var db = Db(Memory(), Guid.NewGuid()); var (agency, room, plan) = await Seed(db);
        db.AgencyRoomPrices.RemoveRange(db.AgencyRoomPrices); room.BasePrice = 1000.25m;
        var first = new RatePlan { Name = "Esnek", AdjustmentPercent = -10, SortOrder = 1 };
        var nonref = new RatePlan { Name = "İade edilmez", NonRefundable = true, SortOrder = 0 };
        db.SiteSettings.Add(new() { Key = ChildPolicy.BandsKey, Value = ChildPolicy.Create([new(17, ChildFeeKind.Fixed, 100)]).Policy!.Serialize() });
        db.RatePlans.AddRange(first, nonref); db.RoomPricings.Add(new() { RoomId = room.Id, StartDate = Day, EndDate = Day.AddDays(3), Price = 9999 });
        await db.SaveChangesAsync();
        var quote = await Service(db).CalculatePriceAsync(agency.Id, room.Id, Day, Day.AddDays(3), 2, plan.Id);
        Assert.Equal(3601, quote.Total); Assert.Equal(new int?[] { null, first.Id, plan.Id }, quote.Options.Select(o => o.RatePlanId));
        var form = Booking(room.Id, plan.Id); form.ChildCount = 1; form.ChildAges = [4];
        Assert.True((await Service(db).CreateReservationAsync(agency.Id, form, null, null)).Success);
        Assert.Equal(quote.Total, (await db.Reservations.SingleAsync()).TotalPrice);
    }

    [Fact]
    public async Task OldAgencyBookingKeepsItsLegacyLabelAndTotalOnNameOnlyEdit()
    {
        await using var db = Db(Memory(), Guid.NewGuid()); var (agency, room, _) = await Seed(db);
        var old = new Reservation { AgencyId = agency.Id, RoomId = room.Id, GuestName = "Legacy", GuestCount = 2,
            CheckInDate = Day, CheckOutDate = Day.AddDays(3), BreakfastIncluded = true, TotalPrice = 4321, Status = ReservationStatus.Confirmed };
        db.Reservations.Add(old); await db.SaveChangesAsync();
        Assert.True((await Service(db).UpdateReservationAsync(agency.Id, old.Id, new() { RoomId = room.Id, GuestName = "Legacy renamed",
            GuestCount = 2, CheckInDate = Day, CheckOutDate = Day.AddDays(3) })).Success);
        Assert.Null(old.BoardType); Assert.True(old.BreakfastIncluded); Assert.Equal(4321m, old.TotalPrice);
        var listed = Assert.Single(await Service(db).GetReservationsAsync(agency.Id));
        Assert.Equal("Kahvaltı dahil (eski kayıt)", BoardTypes.DescribeTurkish(listed.BoardType, listed.BreakfastIncluded));
    }
}
