using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class GuestRoomCardsHttpTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task CatalogAndWizardShareCardsAndSearchGroupsOnlyMatchingTenantRooms()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "p3-a");
        var other = await SeedAsync(host, "p3-b");
        using var guest = host.Client(hotel.Host);
        using var otherGuest = host.Client(other.Host);

        foreach (var (path, variant) in new[] { ("/", "tile"), ("/Room", "grid"), ("/Reservation/Create", "result") })
        {
            var page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(guest, path));
            var cardCount = Regex.Matches(page, $"data-room-card=\"{variant}\"").Count;
            Assert.Equal(variant == "result" ? 1 : 2, cardCount);
            Assert.Contains("data-card-capacity", page);
        }

        var day = DateTime.Today.AddDays(30);
        var search = $"/Reservation/SearchRooms?checkIn={day:yyyy-MM-dd}&checkOut={day.AddDays(2):yyyy-MM-dd}&guestCount=2";
        using var response = JsonDocument.Parse(await guest.GetStringAsync(search));
        var cards = response.RootElement.GetProperty("singleRooms").EnumerateArray().ToArray();
        Assert.Equal(3, cards.Length);
        Assert.All(cards, card => Assert.Contains("2", card.GetProperty("capacityLabel").GetString()));
        var group = Assert.Single(response.RootElement.GetProperty("roomGroups").EnumerateArray());
        Assert.Equal("Deniz Manzaralı", group.GetProperty("name").GetString());
        Assert.Equal(hotel.Rooms.Take(2), group.GetProperty("ids").EnumerateArray().Select(id => id.GetInt32()));

        using var otherResponse = JsonDocument.Parse(await otherGuest.GetStringAsync(search));
        Assert.All(otherResponse.RootElement.GetProperty("singleRooms").EnumerateArray(),
            card => Assert.DoesNotContain(card.GetProperty("id").GetInt32(), hotel.Rooms));
        using var details = await otherGuest.GetAsync($"/Room/Details/{hotel.Rooms[0]}");
        using var info = await otherGuest.GetAsync($"/Reservation/RoomInfo?id={hotel.Rooms[0]}");
        Assert.Equal(HttpStatusCode.NotFound, details.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, info.StatusCode);
    }

    private static async Task<(string Host, int[] Rooms)> SeedAsync(IsolatedSaasHost host, string slug)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var result = await services.GetRequiredService<TenantOnboardingService>().CreateAsync(slug, slug,
            $"{slug}@example.test", IsolatedSaasHost.Password, "Synthetic Owner");
        var catalog = services.GetRequiredService<TenantCatalogService>();
        var domain = await catalog.AddDomainAsync(result.Tenant.Id, $"{slug}.localhost");
        await catalog.VerifyDomainAsync(result.Tenant.Id, domain.Id);
        await catalog.SetActiveAsync(result.Tenant.Id, true);
        await services.GetRequiredService<TenantAccessService>().InitializeJobAsync(result.Tenant.Id);
        await services.GetRequiredService<ISiteSettingService>().SetValueAsync("setup_completed", "true");

        var db = services.GetRequiredService<ApplicationDbContext>();
        var type = new RoomType { Name = "Deniz Manzaralı", BasePrice = 1000 };
        var rooms = Enumerable.Range(1, 3).Select(i => new Room
        {
            RoomType = type, RoomCode = $"10{i}", Name = $"Oda 10{i}", IsActive = true,
            Capacity = 2, BaseGuestCount = 2, BasePrice = 1000, ViewDescription = i == 3 ? "Bahçe" : "Deniz"
        }).ToArray();
        db.Rooms.AddRange(rooms);
        await db.SaveChangesAsync();
        return (domain.Host, rooms.Select(room => room.Id).ToArray());
    }
}
