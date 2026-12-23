using System.Net;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ConfirmationAndGuestRoomKeepCentsInEveryLanguage()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var hotel = await HotelAsync(host, "r2-cents");
        int id; string token;
        await using (var scope = await RepriceScopeAsync(host, hotel.Id))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var room = await db.Rooms.SingleAsync(r => r.Id == hotel.Room);
            room.BasePrice = 1399.50m;
            var row = new Reservation { RoomId = room.Id, GuestName = "R2 Synthetic Guest", GuestCount = 2,
                CheckInDate = Day, CheckOutDate = Day.AddDays(1), Status = ReservationStatus.Confirmed,
                TotalPrice = 1399.50m, PaidAmount = 700.25m, Source = ReservationSources.Direct };
            db.Reservations.Add(row); await db.SaveChangesAsync();
            id = row.Id; token = row.GuestAccessToken!;
        }
        using var guest = host.Client(hotel.Host);
        foreach (var lang in new[] { "tr", "en", "ar" })
        {
            var prefix = lang == "tr" ? "" : "/" + lang;
            var html = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(guest, $"{prefix}/Reservation/Confirmation/{id}?t={token}"));
            Assert.Contains("₺1.399,50", html); Assert.Contains("₺700,25", html);
            Assert.DoesNotContain("₺1.400", html);
            var room = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(guest, $"{prefix}/Room/Details/{hotel.Room}"));
            Assert.Contains("₺1.399,50", room);
            Assert.Contains("money-format.js", room);
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RepriceAllowsDirectWebAndPanelGroupsButKeepsChannelOriginsAndUidsBlocked()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var hotel = await HotelAsync(host, "r2-group");
        var (id, _) = await RepriceBookingAsync(host, hotel);
        using var owner = host.Client(hotel.Host); await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        foreach (var mode in new[] { "web-group", "panel-group", "ical-uid", "channex", "channel-group" })
        {
            await using (var scope = await RepriceScopeAsync(host, hotel.Id))
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var row = await db.Reservations.SingleAsync();
                row.ExternalId = mode switch {
                    "ical-uid" => "synthetic-uid@example.test", "channex" => "channex:synthetic",
                    _ => ReservationGroupKey.Prefix + mode };
                row.ImportOwner = mode == "channel-group" ? "channex:synthetic" : null;
                row.Source = ReservationSources.Direct; row.Currency = "TL";
                row.Notes = mode == "panel-group" ? "Grup rezervasyonu — panel" : "Grup rezervasyonu — web";
                await db.SaveChangesAsync();
            }
            var before = await RepriceDigestAsync(host, hotel);
            var result = await JsonAsync(owner, RepriceUrl(id, hotel.Room));
            var eligible = mode is "web-group" or "panel-group";
            Assert.True(result.GetProperty("success").GetBoolean());
            Assert.Equal(eligible, result.GetProperty("eligible").GetBoolean());
            if (eligible) Assert.Equal(672.5m, result.GetProperty("totalPrice").GetDecimal());
            else Assert.Equal("Kanal rezervasyonu; fiyat kanaldan gelir.", result.GetProperty("reason").GetString());
            Assert.Equal(before, await RepriceDigestAsync(host, hotel));
        }
    }
}
