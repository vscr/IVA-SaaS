using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Heritage kalış kuralları: en az/en çok gece (giriş gününe göre), giriş/çıkış kapalı gün ve satışı durdurulan gece, oda başına.
// Korunan kurallar:
//   • Misafir sitesi ve acente kurala uymayan konaklamayı alamaz; panel (IsAdminOverride) uyarıyla geçer.
//   • Yeni kural aynı odanın eski kuralının o günlerini devralır (kesme/bölme); boş/1 yalnız kaldırır; geçmişe dokunulmaz.
//   • Channex oda tipine tipteki odaların en sıkı değeri gider.
public sealed class StayRuleTests
{
    private static readonly DateTime Base = DateTime.Today.AddDays(30);

    // ===== HESAP (saf) =====

    [Fact]
    public void Rule_applies_by_check_in_day_and_the_largest_overlapping_rule_wins()
    {
        var rules = new[]
        {
            new StayRestriction { RoomId = 1, StartDate = Base, EndDate = Base.AddDays(9), MinNights = 3 },
            new StayRestriction { RoomId = 1, StartDate = Base.AddDays(5), EndDate = Base.AddDays(5), MinNights = 5 },
            new StayRestriction { RoomId = 2, StartDate = Base, EndDate = Base.AddDays(9), MinNights = 7 }
        };
        Assert.Equal(1, StayRules.MinNightsFor(rules, 1, Base.AddDays(-1)));
        Assert.Equal(3, StayRules.MinNightsFor(rules, 1, Base));
        Assert.Equal(3, StayRules.MinNightsFor(rules, 1, Base.AddDays(9)));    // bitiş günü dahil
        Assert.Equal(5, StayRules.MinNightsFor(rules, 1, Base.AddDays(5)));
        Assert.Equal(1, StayRules.MinNightsFor(rules, 1, Base.AddDays(10)));
    }

    [Fact]
    public void Guest_error_reports_arrival_then_departure_then_min_stay()
    {
        var all = new StayRuleCheck(Base, Base.AddDays(1), 3, ArrivalClosed: true, DepartureClosed: true);
        string Turkish(string _, string tr) => tr;
        Assert.Contains("giriş yapılamaz", StayRules.GuestError(all, "Oda", Turkish));
        Assert.Contains("çıkış yapılamaz", StayRules.GuestError(all with { ArrivalClosed = false }, "Oda", Turkish));
        Assert.Equal("Oda için bu tarihlerde en az 3 gece konaklama gerekir.",
            StayRules.GuestError(all with { ArrivalClosed = false, DepartureClosed = false }, "Oda", Turkish));
        Assert.Null(StayRules.GuestError(new StayRuleCheck(Base, Base.AddDays(3), 3, false, false), "Oda", Turkish));

        var warning = StayRules.PanelWarning("Oda", all)!;
        Assert.Contains("girişe kapalı", warning);
        Assert.Contains("çıkışa kapalı", warning);
        Assert.Contains("en az 3 gece", warning);
    }

    [Fact]
    public void Channex_room_type_gets_the_strictest_member_rule()
    {
        var a = new Room { Id = 1 };
        var b = new Room { Id = 2 };
        var day = DateOnly.FromDateTime(Base);
        var rules = new[] { new StayRestriction { RoomId = 2, StartDate = Base, EndDate = Base, MinNights = 4 } };
        var closures = new[] { new StayDayClosure { RoomId = 1, Date = Base, ClosedToDeparture = true } };

        Assert.Equal((4, false, true, false, 0), ChannexAri.RoomStayRules([a, b], day, rules, closures));
        Assert.Equal((1, false, true, false, 0), ChannexAri.RoomStayRules([a], day, rules, closures));
        Assert.Equal((1, false, false, false, 0), ChannexAri.RoomStayRules([a, b], day.AddDays(1), rules, closures));
    }

    [Fact]
    public void Channex_room_type_stop_sells_if_any_member_does_and_takes_the_smallest_maximum()
    {
        var a = new Room { Id = 1 };
        var b = new Room { Id = 2 };
        var c = new Room { Id = 3 };
        var day = DateOnly.FromDateTime(Base);
        var rules = new[]
        {
            new StayRestriction { RoomId = 1, StartDate = Base, EndDate = Base, MinNights = 1, MaxNights = 7 },
            new StayRestriction { RoomId = 2, StartDate = Base, EndDate = Base, MinNights = 2, MaxNights = 4 }
        };
        var closures = new[] { new StayDayClosure { RoomId = 3, Date = Base, StopSell = true } };

        Assert.Equal((2, false, false, true, 4), ChannexAri.RoomStayRules([a, b, c], day, rules, closures));
        Assert.Equal((1, false, false, false, 7), ChannexAri.RoomStayRules([a], day, rules, closures));
        // Kuralı olmayan oda en çok geceyi "sınırsız" yapmaz; hiçbirinde yoksa 0 (Channex: sınır yok).
        Assert.Equal((1, false, false, true, 7), ChannexAri.RoomStayRules([a, c], day, rules, closures));
        Assert.Equal((1, false, false, false, 0), ChannexAri.RoomStayRules([a, b, c], day.AddDays(1), rules, closures));
    }

    // ===== SERVİS (bellek içi) =====

    [Fact]
    public async Task New_min_stay_takes_over_overlapping_days_and_empty_value_removes()
    {
        await using var db = Db(Memory());
        var room = await RoomAsync(db);
        var service = new StayRuleService(db);

        Assert.True((await service.SetMinStayAsync([room], Base, Base.AddDays(29), 3)).Success);
        Assert.True((await service.SetMinStayAsync([room], Base.AddDays(10), Base.AddDays(12), 5)).Success);
        Assert.Equal(new[] { (0, 9, 3), (10, 12, 5), (13, 29, 3) }, await RulesAsync(db));

        Assert.True((await service.SetMinStayAsync([room], Base.AddDays(12), Base.AddDays(14), null)).Success);
        Assert.Equal(new[] { (0, 9, 3), (10, 11, 5), (15, 29, 3) }, await RulesAsync(db));

        Assert.False((await service.SetMinStayAsync([room], Base.AddDays(5), Base, 3)).Success);              // ters aralık
        Assert.False((await service.SetMinStayAsync([room], DateTime.Today.AddDays(-9), DateTime.Today.AddDays(-2), 3)).Success); // geçmiş
        Assert.False((await service.SetMinStayAsync([room], Base, Base, StayRules.MaxMinNights + 1)).Success);
        Assert.False((await service.SetMinStayAsync([room + 999], Base, Base, 3)).Success);                 // bilinmeyen oda
        Assert.False((await service.SetMinStayAsync([], Base, Base, 3)).Success);

        // Bugünden önce başlayan aralık bugünden itibaren yazılır.
        Assert.True((await service.SetMinStayAsync([room], DateTime.Today.AddDays(-3), DateTime.Today.AddDays(1), 2)).Success);
        Assert.Equal(DateTime.Today, (await db.StayRestrictions.SingleAsync(r => r.MinNights == 2)).StartDate);
    }

    [Fact]
    public async Task Day_closures_follow_weekdays_replace_and_are_listed_as_one_row()
    {
        await using var db = Db(Memory());
        var room = await RoomAsync(db);
        var service = new StayRuleService(db);
        var monday = Base.AddDays(((int)DayOfWeek.Monday - (int)Base.DayOfWeek + 7) % 7);
        var saturday = monday.AddDays(5);

        var set = await service.SetDayClosuresAsync([room], monday, monday.AddDays(20), true, false, [DayOfWeek.Saturday]);
        Assert.True(set.Success, set.Error);
        Assert.Equal(3, set.Changed);
        var row = Assert.Single(await service.ListUpcomingClosuresAsync());
        Assert.Equal((saturday, saturday.AddDays(14), 3), (row.StartDate, row.EndDate, row.DayCount));
        Assert.Equal(new[] { DayOfWeek.Saturday }, row.Weekdays);
        Assert.True(row.ClosedToArrival);
        Assert.False(row.ClosedToDeparture);

        // Aynı gün yeniden: tür değişir, ikinci satır açılmaz.
        Assert.True((await service.SetDayClosuresAsync([room], saturday, saturday, true, true, [])).Success);
        Assert.Equal(3, await db.StayDayClosures.CountAsync());
        Assert.True((await db.StayDayClosures.SingleAsync(c => c.Date == saturday)).ClosedToDeparture);

        // İki kutu boş = kaldır; hafta günü seçimine uymayan aralık reddedilir.
        Assert.Equal(1, (await service.SetDayClosuresAsync([room], saturday, saturday, false, false, [])).Changed);
        Assert.False((await service.SetDayClosuresAsync([room], monday, monday.AddDays(1), true, false, [DayOfWeek.Sunday])).Success);
        Assert.Equal(2, await service.DeleteClosuresAsync((await db.StayDayClosures.Select(c => c.Id).ToListAsync())));
    }

    // ===== UYGULAMA =====

    [Fact]
    public async Task Website_rejects_rule_breaking_stays_but_admin_entries_pass()
    {
        await using var db = Db(Memory());
        var room = await RoomAsync(db);
        var service = new StayRuleService(db);
        Assert.True((await service.SetMinStayAsync([room], Base, Base.AddDays(5), 3)).Success);
        Assert.True((await service.SetDayClosuresAsync([room], Base.AddDays(10), Base.AddDays(10), true, false, [])).Success);
        Assert.True((await service.SetDayClosuresAsync([room], Base.AddDays(20), Base.AddDays(20), false, true, [])).Success);
        var reservations = Website(db);

        var (ok, error, _) = await reservations.CreateReservationAsync(Booking(room, Base, 2));
        Assert.False(ok);
        Assert.Equal("Oda için bu tarihlerde en az 3 gece konaklama gerekir.", error);
        Assert.Contains("giriş yapılamaz", (await reservations.CreateReservationAsync(Booking(room, Base.AddDays(10), 3))).Error);
        Assert.Contains("çıkış yapılamaz", (await reservations.CreateReservationAsync(Booking(room, Base.AddDays(17), 3))).Error);
        Assert.Equal(0, await db.Reservations.CountAsync());

        Assert.True((await reservations.CreateReservationAsync(Booking(room, Base, 3))).Success);
        Assert.True((await reservations.CreateReservationAsync(Booking(room, Base.AddDays(6), 1))).Success);   // kural dışı giriş günü

        var admin = Booking(room, Base.AddDays(10), 1);
        admin.IsAdminOverride = true;
        Assert.True((await reservations.CreateReservationAsync(admin)).Success);
        Assert.NotNull(await service.PanelWarningAsync(room, Base.AddDays(10), Base.AddDays(11)));
        Assert.Null(await service.PanelWarningAsync(room, Base.AddDays(12), Base.AddDays(13)));
    }

    [Fact]
    public async Task Agency_bookings_follow_the_rules()
    {
        await using var db = Db(Memory());
        var room = await RoomAsync(db);
        Assert.True((await new StayRuleService(db).SetMinStayAsync([room], Base, Base, 4)).Success);
        var agency = new Agency { Name = "Test Acenta" };
        db.Agencies.Add(agency);
        await db.SaveChangesAsync();
        var agencies = new AgencyService(db, new BlockedDateService(db, Cache()));

        var (ok, error, _, _) = await agencies.CreateReservationAsync(agency.Id, new AgencyReservationCreateDto
        {
            RoomId = room, CheckInDate = Base, CheckOutDate = Base.AddDays(2), GuestName = "Acente", GuestCount = 2
        }, null, null);
        Assert.False(ok);
        Assert.Contains("en az 4 gece", error);

        Assert.True((await agencies.CreateReservationAsync(agency.Id, new AgencyReservationCreateDto
        {
            RoomId = room, CheckInDate = Base, CheckOutDate = Base.AddDays(4), GuestName = "Acente", GuestCount = 2
        }, null, null)).Success);
    }

    [Fact]
    public async Task Agency_bookings_validate_and_preserve_child_ages()
    {
        await using var db = Db(Memory());
        var roomId = await RoomAsync(db);
        var room = await db.Rooms.SingleAsync(r => r.Id == roomId);
        room.MaxChildren = 2;
        var agency = new Agency { Name = "Test Acenta" };
        db.Agencies.Add(agency);
        await db.SaveChangesAsync();
        var service = new AgencyService(db, new BlockedDateService(db, Cache()));
        var booking = new AgencyReservationCreateDto
        {
            RoomId = roomId, CheckInDate = Base, CheckOutDate = Base.AddDays(2),
            GuestName = "Aile", GuestCount = 2, ChildCount = 2
        };

        Assert.False((await service.CreateReservationAsync(agency.Id, booking, null, null)).Success);
        booking.ChildAges = [4, 6];
        var created = await service.CreateReservationAsync(agency.Id, booking, null, null);
        Assert.True(created.Success, created.Error);
        var listed = Assert.Single(await service.GetReservationsAsync(agency.Id));
        Assert.Equal(2, listed.ChildCount);
        Assert.Equal(new[] { 4, 6 }, ChildPolicy.ParseAges(listed.ChildAges));

        var update = new AgencyReservationUpdateDto
        {
            RoomId = roomId, CheckInDate = Base, CheckOutDate = Base.AddDays(2),
            GuestName = "Aile", GuestCount = 2, ChildCount = 2, ChildAges = [3, 5]
        };
        var changed = await service.UpdateReservationAsync(agency.Id, created.ReservationId!.Value, update);
        Assert.True(changed.Success, changed.Error);
        Assert.Equal(new[] { 3, 5 }, ChildPolicy.ParseAges((await service.GetReservationsAsync(agency.Id)).Single().ChildAges));

        update.ChildCount = 3;
        update.ChildAges = [3, 5, 6];
        Assert.False((await service.UpdateReservationAsync(agency.Id, created.ReservationId.Value, update)).Success);
    }

    // ===== EN ÇOK GECE VE SATIŞ DURDURMA =====

    [Fact]
    public void Max_stay_takes_the_smallest_rule_by_check_in_and_stop_sell_covers_nights_but_not_the_departure_day()
    {
        var rules = new[]
        {
            new StayRestriction { RoomId = 1, StartDate = Base, EndDate = Base.AddDays(9), MinNights = 1, MaxNights = 7 },
            new StayRestriction { RoomId = 1, StartDate = Base.AddDays(5), EndDate = Base.AddDays(5), MinNights = 2, MaxNights = 4 },
            new StayRestriction { RoomId = 1, StartDate = Base.AddDays(20), EndDate = Base.AddDays(20), MinNights = 3 }
        };
        Assert.Null(StayRules.MaxNightsFor(rules, 1, Base.AddDays(-1)));
        Assert.Equal(7, StayRules.MaxNightsFor(rules, 1, Base.AddDays(9)));     // bitiş günü dahil
        Assert.Equal(4, StayRules.MaxNightsFor(rules, 1, Base.AddDays(5)));     // en küçüğü
        Assert.Null(StayRules.MaxNightsFor(rules, 1, Base.AddDays(20)));        // yalnız en az gece olan satır
        Assert.Null(StayRules.MaxNightsFor(rules, 2, Base));
        Assert.Equal(1, StayRules.MinNightsFor(rules, 1, Base));                // yalnız en çok gece olan satır en az geceyi etkilemez
        Assert.Null(StayRules.Excess(7, Base, Base.AddDays(7)));
        Assert.Equal(7, StayRules.Excess(7, Base, Base.AddDays(8)));
        Assert.Null(StayRules.Excess(null, Base, Base.AddDays(400)));

        var closures = new[]
        {
            new StayDayClosure { RoomId = 1, Date = Base.AddDays(5), StopSell = true },
            new StayDayClosure { RoomId = 1, Date = Base.AddDays(3), StopSell = true },
            new StayDayClosure { RoomId = 1, Date = Base.AddDays(1), ClosedToArrival = true }
        };
        Assert.Equal(Base.AddDays(3), StayRules.FirstStopSellNight(closures, 1, Base, Base.AddDays(6)));
        Assert.Null(StayRules.FirstStopSellNight(closures, 1, Base, Base.AddDays(3)));                      // çıkış günü gece değil
        Assert.Equal(Base.AddDays(3), StayRules.FirstStopSellNight(closures, 1, Base.AddDays(3), Base.AddDays(4))); // giriş gecesi dahil
        Assert.Null(StayRules.FirstStopSellNight(closures, 2, Base, Base.AddDays(6)));
        Assert.False(StayRules.StopSold(closures, 1, Base.AddDays(1)));
        Assert.True(StayRules.StopSold(closures, 1, Base.AddDays(5)));

        var check = StayRules.Check(rules, closures, 1, Base.AddDays(5), Base.AddDays(10));
        Assert.Equal((4, 4, Base.AddDays(5)), (check.MaxNights, check.Excess, check.StopSellNight));
        Assert.True(check.StopSell);
        Assert.False(check.Ok);
        Assert.True(StayRules.Check(rules, closures, 1, Base.AddDays(6), Base.AddDays(13)).Ok);
    }

    [Fact]
    public void Guest_error_reports_stop_sell_first_and_max_stay_last_and_the_panel_lists_every_rule()
    {
        string Turkish(string _, string tr) => tr;
        var all = new StayRuleCheck(Base, Base.AddDays(9), 10, ArrivalClosed: true, DepartureClosed: true,
            MaxNights: 5, StopSellNight: Base.AddDays(2));
        Assert.Equal($"Oda için {Base.AddDays(2):dd.MM.yyyy} gecesi satışa kapalı.", StayRules.GuestError(all, "Oda", Turkish));
        Assert.Equal("reservation.err.stop_sell", StayRules.GuestError(all, "Oda", (key, _) => key));
        Assert.Contains("giriş yapılamaz", StayRules.GuestError(all with { StopSellNight = null }, "Oda", Turkish));
        Assert.Contains("en az 10 gece", StayRules.GuestError(all with { StopSellNight = null, ArrivalClosed = false, DepartureClosed = false }, "Oda", Turkish));
        var tooLong = all with { StopSellNight = null, ArrivalClosed = false, DepartureClosed = false, MinNights = 1 };
        Assert.Equal("Oda için bu tarihlerde en fazla 5 gece konaklanabilir.", StayRules.GuestError(tooLong, "Oda", Turkish));
        Assert.Equal("reservation.err.max_stay", StayRules.GuestError(tooLong, "Oda", (key, _) => key));
        Assert.Null(StayRules.GuestError(tooLong with { CheckOut = Base.AddDays(5) }, "Oda", Turkish));

        var warning = StayRules.PanelWarning("Oda", all)!;
        Assert.Contains("gecesi satışa kapalı (satış durduruldu)", warning);
        Assert.Contains("girişe kapalı", warning);
        Assert.Contains("çıkışa kapalı", warning);
        Assert.Contains("en az 10 gece", warning);
        Assert.Contains("en çok 5 gece", warning);
        Assert.Null(StayRules.PanelWarning("Oda", tooLong with { CheckOut = Base.AddDays(5) }));
    }

    [Fact]
    public async Task Min_and_max_stay_share_days_without_overwriting_each_other_and_min_above_max_is_rejected()
    {
        await using var db = Db(Memory());
        var room = await RoomAsync(db);
        var service = new StayRuleService(db);

        Assert.True((await service.SetMinStayAsync([room], Base, Base.AddDays(9), 3)).Success);
        var max = await service.SetMaxStayAsync([room], Base.AddDays(5), Base.AddDays(14), 7);
        Assert.True(max.Success, max.Error);
        var nights = await NightsAsync(db, room, 16);
        Assert.Equal((3, (int?)null), nights[0]);
        Assert.Equal((3, (int?)7), nights[5]);
        Assert.Equal((1, (int?)7), nights[12]);
        Assert.Equal((1, (int?)null), nights[15]);

        // En az gece en çok geceyi korur.
        Assert.True((await service.SetMinStayAsync([room], Base.AddDays(8), Base.AddDays(12), 5)).Success);
        nights = await NightsAsync(db, room, 16);
        Assert.Equal((5, (int?)7), nights[8]);
        Assert.Equal((5, (int?)7), nights[12]);
        Assert.Equal((1, (int?)7), nights[13]);
        await AssertNoOverlapAsync(db);

        // En az gece en çok geceden büyük olamaz: tek çağrıda hiçbir şey yazılmaz.
        var before = await RowsAsync(db);
        var conflict = await service.SetMinStayAsync([room], Base.AddDays(6), Base.AddDays(6), 8);
        Assert.False(conflict.Success);
        Assert.Contains("en çok geceden", conflict.Error);
        Assert.False((await service.SetMaxStayAsync([room], Base, Base.AddDays(2), 2)).Success);
        Assert.False((await service.SetMaxStayAsync([room], Base, Base, StayRules.MaxMaxNights + 1)).Success);
        Assert.False((await service.SetMaxStayAsync([room], Base, Base, -1)).Success);
        Assert.False((await service.SetMaxStayAsync([room], DateTime.Today.AddDays(-9), DateTime.Today.AddDays(-2), 3)).Success);
        Assert.Equal(before, await RowsAsync(db));

        var listed = await service.ListUpcomingAsync();
        Assert.Contains(listed, r => r.MinNights == 5 && r.MaxNights == 7);
        Assert.Contains(listed, r => r.MinNights == 1 && r.MaxNights == 7);

        // En çok geceyi kaldırmak en az geceyi korur; iki alanı da boş kalan satır tutulmaz.
        Assert.True((await service.SetMaxStayAsync([room], Base, Base.AddDays(30), null)).Success);
        nights = await NightsAsync(db, room, 16);
        Assert.All(nights, n => Assert.Null(n.Max));
        Assert.Equal(3, nights[0].Min);
        Assert.Equal(5, nights[8].Min);
        Assert.Equal(1, nights[13].Min);
        Assert.DoesNotContain(await db.StayRestrictions.AsNoTracking().ToListAsync(), r => r.MinNights <= 1 && r.MaxNights == null);
        await AssertNoOverlapAsync(db);
    }

    [Fact]
    public async Task Stop_sell_keeps_arrival_and_departure_flags_and_a_row_is_removed_only_when_all_three_are_clear()
    {
        await using var db = Db(Memory());
        var room = await RoomAsync(db);
        var service = new StayRuleService(db);

        Assert.True((await service.SetDayClosuresAsync([room], Base, Base.AddDays(1), true, false, [])).Success);
        var stop = await service.SetStopSellAsync([room], Base.AddDays(1), Base.AddDays(2), true, []);
        Assert.True(stop.Success, stop.Error);
        Assert.Equal(2, stop.Changed);
        Assert.Equal(new[] { (0, true, false, false), (1, true, false, true), (2, false, false, true) }, await ClosuresAsync(db));

        // Giriş/çıkış kaldırmak satış durdurmayı korur; yalnız boş kalan satır silinir.
        Assert.True((await service.SetDayClosuresAsync([room], Base, Base.AddDays(2), false, false, [])).Success);
        Assert.Equal(new[] { (1, false, false, true), (2, false, false, true) }, await ClosuresAsync(db));

        // Satış durdurmayı kaldırmak giriş/çıkış kapanışını korur.
        Assert.True((await service.SetDayClosuresAsync([room], Base.AddDays(1), Base.AddDays(1), false, true, [])).Success);
        Assert.Equal(2, (await service.SetStopSellAsync([room], Base.AddDays(1), Base.AddDays(2), false, [])).Changed);
        Assert.Equal(new[] { (1, false, true, false) }, await ClosuresAsync(db));

        // Haftanın günüyle girilen satış durdurma tek satır listelenir.
        var monday = Base.AddDays(10 + ((int)DayOfWeek.Monday - (int)Base.AddDays(10).DayOfWeek + 7) % 7);
        var saturday = monday.AddDays(5);
        var weekly = await service.SetStopSellAsync([room], monday, monday.AddDays(20), true, [DayOfWeek.Saturday]);
        Assert.True(weekly.Success, weekly.Error);
        Assert.Equal(3, weekly.Changed);
        var row = Assert.Single(await service.ListUpcomingClosuresAsync(), r => r.StopSell);
        Assert.Equal((saturday, saturday.AddDays(14), 3, false, false), (row.StartDate, row.EndDate, row.DayCount, row.ClosedToArrival, row.ClosedToDeparture));
        Assert.Equal(new[] { DayOfWeek.Saturday }, row.Weekdays);
        Assert.False(Assert.Single(await service.ListUpcomingClosuresAsync(), r => !r.StopSell).StopSell);

        Assert.False((await service.SetStopSellAsync([room], DateTime.Today.AddDays(-9), DateTime.Today.AddDays(-2), true, [])).Success);
        Assert.Equal(3, await service.DeleteClosuresAsync(row.Ids));
        Assert.Equal(1, await db.StayDayClosures.CountAsync());
    }

    [Fact]
    public async Task Website_and_agency_reject_stop_sold_nights_and_too_long_stays_but_admin_entries_pass_with_a_warning()
    {
        await using var db = Db(Memory());
        var room = await RoomAsync(db);
        var service = new StayRuleService(db);
        Assert.True((await service.SetStopSellAsync([room], Base.AddDays(3), Base.AddDays(3), true, [])).Success);
        Assert.True((await service.SetMaxStayAsync([room], Base.AddDays(10), Base.AddDays(10), 4)).Success);
        var reservations = Website(db);

        Assert.Equal($"Oda için {Base.AddDays(3):dd.MM.yyyy} gecesi satışa kapalı.",
            (await reservations.CreateReservationAsync(Booking(room, Base.AddDays(1), 3))).Error);
        Assert.Equal("Oda için bu tarihlerde en fazla 4 gece konaklanabilir.",
            (await reservations.CreateReservationAsync(Booking(room, Base.AddDays(10), 5))).Error);
        Assert.Equal(0, await db.Reservations.CountAsync());

        Assert.True((await reservations.CreateReservationAsync(Booking(room, Base, 3))).Success);              // çıkış günü satışa kapalı gece olabilir
        Assert.True((await reservations.CreateReservationAsync(Booking(room, Base.AddDays(10), 4))).Success);
        Assert.True((await reservations.CreateReservationAsync(Booking(room, Base.AddDays(15), 9))).Success);  // kural giriş gününe göre

        var admin = Booking(room, Base.AddDays(3), 1);
        admin.IsAdminOverride = true;
        Assert.True((await reservations.CreateReservationAsync(admin)).Success);
        Assert.Contains("satışa kapalı", await service.PanelWarningAsync(room, Base.AddDays(3), Base.AddDays(4)));
        Assert.Contains("en çok 4 gece", await service.PanelWarningAsync(room, Base.AddDays(10), Base.AddDays(16)));
        Assert.Null(await service.PanelWarningAsync(room, Base.AddDays(4), Base.AddDays(5)));

        Assert.True((await service.SetStopSellAsync([room], Base.AddDays(41), Base.AddDays(41), true, [])).Success);
        Assert.True((await service.SetMaxStayAsync([room], Base.AddDays(50), Base.AddDays(50), 2)).Success);
        var agency = new Agency { Name = "Test Acenta" };
        db.Agencies.Add(agency);
        await db.SaveChangesAsync();
        var agencies = new AgencyService(db, new BlockedDateService(db, Cache()));
        AgencyReservationCreateDto AgencyBooking(int from, int nights) => new()
        {
            RoomId = room, CheckInDate = Base.AddDays(from), CheckOutDate = Base.AddDays(from + nights), GuestName = "Acente", GuestCount = 2
        };
        Assert.Contains("satışa kapalı", (await agencies.CreateReservationAsync(agency.Id, AgencyBooking(40, 2), null, null)).Error);
        Assert.Contains("en fazla 2 gece", (await agencies.CreateReservationAsync(agency.Id, AgencyBooking(50, 3), null, null)).Error);
        Assert.True((await agencies.CreateReservationAsync(agency.Id, AgencyBooking(50, 2), null, null)).Success);
    }

    [Fact]
    public async Task Stop_sold_night_is_closed_on_the_guest_calendars_and_writes_refresh_the_cache()
    {
        await using var db = Db(Memory());
        var room = await RoomAsync(db);
        var cache = Cache();
        var calendar = new CalendarService(db, cache);
        var service = new StayRuleService(db, new TenantAvailabilityCache(cache));
        var night = Base.AddDays(2);

        Assert.All((await calendar.GetPublicAvailabilityGridAsync(Base, 5)).Rooms.Single().Nights,
            n => Assert.Equal(AvailabilityNightStatus.Available, n.Status));
        Assert.Equal("available", (await calendar.GetPublicRoomCalendarAsync(room, night.Year, night.Month)).Days.Single(d => d.Date == night).Status);

        Assert.True((await service.SetStopSellAsync([room], night, night, true, [])).Success);
        var nights = (await calendar.GetPublicAvailabilityGridAsync(Base, 5)).Rooms.Single().Nights;
        Assert.Equal(AvailabilityNightStatus.Closed, nights[2].Status);
        Assert.Equal(AvailabilityNightStatus.Available, nights[1].Status);
        Assert.Equal(AvailabilityNightStatus.Available, nights[3].Status);
        Assert.Equal("blocked", (await calendar.GetPublicRoomCalendarAsync(room, night.Year, night.Month)).Days.Single(d => d.Date == night).Status);

        // Giriş/çıkış kapanışı geceyi kapatmaz; satış durdurma kaldırılınca gece yeniden açık.
        Assert.True((await service.SetDayClosuresAsync([room], Base.AddDays(3), Base.AddDays(3), true, true, [])).Success);
        Assert.True((await service.SetStopSellAsync([room], night, night, false, [])).Success);
        Assert.All((await calendar.GetPublicAvailabilityGridAsync(Base, 5)).Rooms.Single().Nights,
            n => Assert.Equal(AvailabilityNightStatus.Available, n.Status));
        Assert.Equal("available", (await calendar.GetPublicRoomCalendarAsync(room, night.Year, night.Month)).Days.Single(d => d.Date == night).Status);
    }

    // ===== İKİ OTEL (PostgreSQL) =====

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Rules_are_tenant_scoped()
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
            await hotelA.SaveChangesAsync();
            var roomA = await RoomAsync(hotelA);
            var serviceA = new StayRuleService(hotelA);
            Assert.True((await serviceA.SetMinStayAsync([roomA], Base, Base.AddDays(5), 3)).Success);
            Assert.True((await serviceA.SetDayClosuresAsync([roomA], Base, Base, true, true, [])).Success);

            // B oteli A'nın odasına kural koyamaz, A'nın kurallarını göremez ve silemez.
            await using var hotelB = new ApplicationDbContext(options, new TestTenant(b));
            var serviceB = new StayRuleService(hotelB);
            Assert.False((await serviceB.SetMinStayAsync([roomA], Base, Base, 9)).Success);
            Assert.Empty(await serviceB.ListUpcomingAsync());
            Assert.Empty(await serviceB.ListUpcomingClosuresAsync());
            Assert.Equal(0, await serviceB.DeleteManyAsync(await hotelA.StayRestrictions.Select(r => r.Id).ToListAsync()));
            Assert.Equal(0, await serviceB.DeleteClosuresAsync(await hotelA.StayDayClosures.Select(c => c.Id).ToListAsync()));
            Assert.True((await serviceB.CheckAsync(roomA, Base, Base.AddDays(1))).Ok);

            Assert.Equal(3, (await serviceA.CheckAsync(roomA, Base, Base.AddDays(1))).MinNights);
            Assert.Single(await serviceA.ListUpcomingClosuresAsync());
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException("Invalid test database target.");
            await hotelA.Database.EnsureDeletedAsync();
        }
    }

    // ===== MIGRATION 49 ↔ 50 (PostgreSQL) =====

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Stop_sell_and_max_stay_migration_only_adds_columns_and_round_trips_without_losing_rows()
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
            var migrations = platform.Database.GetMigrations().ToArray();
            // Sonraki migration'lar eklendikçe bu test kendi migration'ını adıyla bulur ve yalnız onu geri alır.
            var stay = Array.FindIndex(migrations, m => m.EndsWith("_AddStopSellAndMaxStay", StringComparison.Ordinal));
            Assert.True(stay > 0);
            // Eski sürümün eklediği satır (StopSell yazmaz) varsayılan false alır; MaxNights boş = kural yok.
            Assert.Equal(new[] { "StayDayClosures.StopSell:boolean:NO:false", "StayRestrictions.MaxNights:integer:YES:" },
                await StayColumnsAsync(platform));

            platform.Tenants.Add(new Tenant { Id = tenant, Slug = "stay-rules", Name = "Stay", IsActive = true });
            await platform.SaveChangesAsync();
            await using (var hotel = new ApplicationDbContext(options, new TestTenant(tenant)))
            {
                var room = await RoomAsync(hotel);
                hotel.StayRestrictions.Add(new StayRestriction { RoomId = room, StartDate = Base, EndDate = Base, MinNights = 3, MaxNights = 5 });
                hotel.StayDayClosures.Add(new StayDayClosure { RoomId = room, Date = Base, ClosedToArrival = true, StopSell = true });
                await hotel.SaveChangesAsync();
            }

            // Geri alma yalnız iki sütunu düşürür; satırlar ve diğer alanlar kalır.
            await platform.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>().MigrateAsync(migrations[stay - 1]);
            Assert.Empty(await StayColumnsAsync(platform));
            Assert.Equal(1, await platform.Database.SqlQueryRaw<int>("SELECT count(*)::integer AS \"Value\" FROM \"StayRestrictions\" WHERE \"MinNights\" = 3").SingleAsync());
            Assert.Equal(1, await platform.Database.SqlQueryRaw<int>("SELECT count(*)::integer AS \"Value\" FROM \"StayDayClosures\" WHERE \"ClosedToArrival\"").SingleAsync());

            await platform.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>().MigrateAsync();
            Assert.Empty(await platform.Database.GetPendingMigrationsAsync());
            await using (var hotel = new ApplicationDbContext(options, new TestTenant(tenant)))
            {
                var rule = await hotel.StayRestrictions.AsNoTracking().SingleAsync();
                Assert.Equal((3, (int?)null), (rule.MinNights, rule.MaxNights));
                var closure = await hotel.StayDayClosures.AsNoTracking().SingleAsync();
                Assert.Equal((true, false), (closure.ClosedToArrival, closure.StopSell));
            }
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException("Invalid test database target.");
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private static Task<List<string>> StayColumnsAsync(ApplicationDbContext db) => db.Database.SqlQueryRaw<string>(
        "SELECT table_name || '.' || column_name || ':' || data_type || ':' || is_nullable || ':' || coalesce(column_default, '') AS \"Value\" " +
        "FROM information_schema.columns WHERE table_schema = 'public' AND ((table_name = 'StayDayClosures' AND column_name = 'StopSell') " +
        "OR (table_name = 'StayRestrictions' AND column_name = 'MaxNights'))")
        .OrderBy(s => s).ToListAsync();

    // ===== YARDIMCILAR =====

    private static async Task<(int, int, int)[]> RulesAsync(ApplicationDbContext db) =>
        (await db.StayRestrictions.AsNoTracking().OrderBy(r => r.StartDate).ToListAsync())
            .Select(r => ((r.StartDate - Base).Days, (r.EndDate - Base).Days, r.MinNights)).ToArray();

    // Gün başına geçerli (en az, en çok) gece; satır biçiminden bağımsız.
    private static async Task<(int Min, int? Max)[]> NightsAsync(ApplicationDbContext db, int roomId, int days)
    {
        var rules = await db.StayRestrictions.AsNoTracking().ToListAsync();
        return Enumerable.Range(0, days)
            .Select(i => (StayRules.MinNightsFor(rules, roomId, Base.AddDays(i)), StayRules.MaxNightsFor(rules, roomId, Base.AddDays(i))))
            .ToArray();
    }

    private static async Task<(int, int, int, int?)[]> RowsAsync(ApplicationDbContext db) =>
        (await db.StayRestrictions.AsNoTracking().OrderBy(r => r.StartDate).ToListAsync())
            .Select(r => ((r.StartDate - Base).Days, (r.EndDate - Base).Days, r.MinNights, r.MaxNights)).ToArray();

    // Aynı odada kural satırlarının günleri çakışmaz.
    private static async Task AssertNoOverlapAsync(ApplicationDbContext db)
    {
        foreach (var room in (await db.StayRestrictions.AsNoTracking().ToListAsync()).GroupBy(r => r.RoomId))
        {
            var ordered = room.OrderBy(r => r.StartDate).ToList();
            for (var i = 1; i < ordered.Count; i++) Assert.True(ordered[i].StartDate > ordered[i - 1].EndDate);
        }
    }

    private static async Task<(int, bool, bool, bool)[]> ClosuresAsync(ApplicationDbContext db) =>
        (await db.StayDayClosures.AsNoTracking().OrderBy(c => c.Date).ToListAsync())
            .Select(c => ((c.Date - Base).Days, c.ClosedToArrival, c.ClosedToDeparture, c.StopSell)).ToArray();

    private static ReservationCreateDto Booking(int roomId, DateTime checkIn, int nights) => new()
    {
        RoomId = roomId, CheckInDate = checkIn, CheckOutDate = checkIn.AddDays(nights),
        GuestName = "Misafir", GuestPhone = "5551112233", GuestCount = 2
    };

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

    private static ReservationService Website(ApplicationDbContext db)
    {
        var rooms = new RoomRepository(db);
        var cache = Cache();
        return new ReservationService(new ReservationRepository(db), rooms, new RoomPricingService(new RoomPricingRepository(db), rooms),
            new BlockedDateService(db, cache), new KeyTranslator(), new ExtraServiceService(db), cache, db);
    }

    // Çeviri anahtarını döner: servis Türkçe yedeğe düşer, metin doğrudan karşılaştırılabilir.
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
