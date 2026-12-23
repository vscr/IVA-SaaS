using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Heritage vergi dökümü (TaxPolicy). Korunan kurallar:
//   • Fiyatlar vergiler dahil; döküm toplamdan geriye ayrılır, toplam değişmez. Ek hizmetler tek satır.
//   • Oranlar yalnız misafir sitesi kaydına DONDURULUR; oran sonradan değişse de o rezervasyonun dökümü değişmez.
//   • Döküm kapalıyken ya da panelden alınan kayıtta oran yok, döküm gösterilmez. Karışık oranlı grupta döküm yok.
public sealed class TaxPolicyTests
{
    // ===== HESAP (saf) =====

    [Fact]
    public void Breakdown_sums_to_gross_and_rounding_goes_to_the_last_tax()
    {
        var even = TaxBreakdown.Of(10, 2, 11200, 0)!;
        Assert.Equal((10000m, 1000m, 200m), (even.Net, even.Vat, even.AccommodationTax));

        var odd = TaxBreakdown.Of(10, 2, 1000, 150)!;
        Assert.Equal(892.86m, odd.Net);
        Assert.Equal(89.29m, odd.Vat);
        Assert.Equal(17.85m, odd.AccommodationTax);
        Assert.Equal(1150m, odd.Total);

        var vatOnly = TaxBreakdown.Of(10, 0, 1000, 0)!;
        Assert.Equal((909.09m, 90.91m, 0m), (vatOnly.Net, vatOnly.Vat, vatOnly.AccommodationTax));

        Assert.Null(TaxBreakdown.Of(null, null, 1000, 0));
        Assert.Null(TaxBreakdown.Of(0, 0, 1000, 0));
        Assert.Null(TaxBreakdown.Of(TaxPolicy.Disabled, 1000, 0));
        Assert.Null(TaxBreakdown.Of(new TaxPolicy(false, 10, 2), 1000, 0)); // oran var ama kapalı

        var group = TaxBreakdown.ForReservations([(10m, 2m, 1120m, 0m), (10m, 2m, 2240m, 240m)])!;
        Assert.Equal(3360m, group.Total);
        Assert.Equal(240m, group.Extras);
        Assert.Null(TaxBreakdown.ForReservations([(10m, 2m, 1120m, 0m), (null, null, 1000m, 0m)]));
        Assert.Null(TaxBreakdown.ForReservations([(10m, 2m, 1120m, 0m), (20m, 2m, 1000m, 0m)]));
    }

    [Fact]
    public void Settings_are_parsed_leniently_and_inactive_without_a_rate()
    {
        Assert.Equal(2.5m, TaxPolicy.ParseRate("2,5"));
        Assert.Equal(10m, TaxPolicy.ParseRate(" 10 "));
        Assert.Null(TaxPolicy.ParseRate("-1"));
        Assert.Null(TaxPolicy.ParseRate("101"));
        Assert.Null(TaxPolicy.ParseRate("on"));

        var on = TaxPolicy.FromSettings(Settings(true, "10", "2"));
        Assert.Equal(new TaxPolicy(true, 10, 2), on);
        Assert.Equal(((decimal?)10m, (decimal?)2m), on.Snapshot());
        Assert.False(TaxPolicy.FromSettings(Settings(true, "", "0")).Active);
        Assert.Equal(((decimal?)null, (decimal?)null), TaxPolicy.FromSettings(Settings(false, "10", "2")).Snapshot());
        Assert.False(TaxPolicy.FromSettings(new Dictionary<string, string?>()).Active);
    }

    // ===== DONDURMA (bellek içi) =====

    [Fact]
    public async Task Website_booking_freezes_rates_and_confirmation_keeps_them_after_a_change()
    {
        await using var db = Db();
        var (roomId, extraId) = await RoomWithTransferAsync(db, basePrice: 1000, transfer: 200);
        await SetAsync(db, true, "10", "2");
        var service = Website(db);

        var dto = Booking(roomId);
        dto.SelectedExtraServices.Add(new SelectedExtraServiceDto { ExtraServiceId = extraId });
        var (ok, error, id) = await service.CreateReservationAsync(dto);
        Assert.True(ok, error);

        var saved = await db.Reservations.AsNoTracking().SingleAsync(r => r.Id == id);
        Assert.Equal(2200m, saved.TotalPrice); // 2 gece × 1000 + 200 transfer
        Assert.Equal((10m, 2m), (saved.TaxVatRate, saved.TaxAccommodationRate));

        // Oran sonradan değişse de bu rezervasyonun dökümü değişmez.
        await SetAsync(db, true, "20", "2");
        var confirmation = (await service.GetConfirmationAsync(id!.Value))!;
        Assert.Equal((10m, 2m), (confirmation.TaxVatRate, confirmation.TaxAccommodationRate));
        Assert.Equal(200m, confirmation.ExtrasTotal);
        var fromConfirmation = TaxBreakdown.ForReservations([(confirmation.TaxVatRate, confirmation.TaxAccommodationRate,
            confirmation.TotalPrice, confirmation.ExtrasTotal)])!;
        Assert.Equal((1785.71m, 178.57m, 35.72m, 200m), (fromConfirmation.Net, fromConfirmation.Vat,
            fromConfirmation.AccommodationTax, fromConfirmation.Extras));

        // E-posta/PDF aynı dökümü kayıttaki ek hizmetlerden kurar.
        var reservation = await db.Reservations.AsNoTracking().SingleAsync(r => r.Id == id);
        Assert.Equal(fromConfirmation, await TaxPolicyLoader.BreakdownAsync(db, [reservation]));
    }

    [Fact]
    public async Task Disabled_policy_and_panel_bookings_have_no_breakdown()
    {
        await using var db = Db();
        var (roomId, _) = await RoomWithTransferAsync(db, basePrice: 1000, transfer: 200);
        var service = Website(db);

        await SetAsync(db, false, "10", "2");
        var (ok, error, offId) = await service.CreateReservationAsync(Booking(roomId));
        Assert.True(ok, error);
        var off = await db.Reservations.AsNoTracking().SingleAsync(r => r.Id == offId);
        Assert.Null(off.TaxVatRate);
        Assert.Null(off.TaxAccommodationRate);
        Assert.Null(await TaxPolicyLoader.BreakdownAsync(db, [off]));

        await SetAsync(db, true, "10", "2");
        var admin = Booking(roomId, DateTime.Today.AddDays(60));
        admin.IsAdminOverride = true;
        var (adminOk, adminError, adminId) = await service.CreateReservationAsync(admin);
        Assert.True(adminOk, adminError);
        var panel = await db.Reservations.AsNoTracking().SingleAsync(r => r.Id == adminId);
        Assert.Null(panel.TaxVatRate);
        Assert.Null(await TaxPolicyLoader.BreakdownAsync(db, [panel]));
    }

    [Fact]
    public async Task Group_breakdown_requires_every_room_to_share_the_frozen_rates()
    {
        await using var db = Db();
        var (first, _) = await RoomWithTransferAsync(db, basePrice: 1000, transfer: 200);
        var (second, _) = await RoomWithTransferAsync(db, basePrice: 2000, transfer: 200);
        await SetAsync(db, true, "10", "2");

        var rooms = new[] { Booking(first), Booking(second) };
        foreach (var room in rooms) room.ExternalId = "GRP-TAX00001";
        var (ok, error, ids) = await Website(db).CreateGroupReservationAsync(rooms);
        Assert.True(ok, error);

        var saved = await db.Reservations.AsNoTracking().Where(r => ids.Contains(r.Id)).OrderBy(r => r.Id).ToListAsync();
        var group = (await TaxPolicyLoader.BreakdownAsync(db, saved))!;
        Assert.Equal(6000m, group.Total);
        Assert.Equal(0m, group.Extras);

        var confirmations = await Website(db).GetGroupConfirmationsAsync("GRP-TAX00001");
        Assert.Equal(2, confirmations.Count);
        Assert.All(confirmations, c => Assert.Equal((10m, 2m), (c.TaxVatRate, c.TaxAccommodationRate)));

        saved[1].TaxVatRate = 20m; // farklı oranla alınmış oda: karışık döküm gösterilmez
        Assert.Null(await TaxPolicyLoader.BreakdownAsync(db, saved));
    }

    // ===== YARDIMCILAR =====

    private static Dictionary<string, string?> Settings(bool enabled, string vat, string accommodation) => new()
    {
        [TaxPolicy.EnabledKey] = enabled ? "true" : "false",
        [TaxPolicy.VatRateKey] = vat,
        [TaxPolicy.AccommodationRateKey] = accommodation
    };

    private static async Task SetAsync(ApplicationDbContext db, bool enabled, string vat, string accommodation)
    {
        foreach (var (key, value) in Settings(enabled, vat, accommodation))
        {
            var row = await db.SiteSettings.SingleOrDefaultAsync(s => s.Key == key);
            if (row == null) db.SiteSettings.Add(new SiteSetting { Key = key, Value = value });
            else row.Value = value;
        }
        await db.SaveChangesAsync();
    }

    private static ReservationCreateDto Booking(int roomId, DateTime? checkIn = null)
    {
        var start = checkIn ?? DateTime.Today.AddDays(30);
        return new ReservationCreateDto
        {
            RoomId = roomId, CheckInDate = start, CheckOutDate = start.AddDays(2),
            GuestName = "Misafir", GuestPhone = "5551112233", GuestCount = 2
        };
    }

    private static ApplicationDbContext Db() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning)).Options,
        SingleTenantCompatibility.CreateContext());

    private static async Task<(int RoomId, int ExtraId)> RoomWithTransferAsync(ApplicationDbContext db, decimal basePrice, decimal transfer)
    {
        var room = new Room { Name = "Oda", RoomCode = Guid.NewGuid().ToString("N")[..8], Capacity = 4, BasePrice = basePrice, IsActive = true };
        var extra = new ExtraService { Name = "Transfer", PricingType = ExtraServicePricingType.FixedPerReservation, IsActive = true };
        db.Rooms.Add(room);
        db.ExtraServices.Add(extra);
        await db.SaveChangesAsync();
        db.RoomExtraServices.Add(new RoomExtraService { RoomId = room.Id, ExtraServiceId = extra.Id, Price = transfer });
        await db.SaveChangesAsync();
        return (room.Id, extra.Id);
    }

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
}
