using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Pansiyon tipi uçtan uca (docs/RATE_PLAN_BOARD_TYPES.md, ikinci aşama): panel plan formu tipi ve notu kaydeder; misafir
// aramasında Standart'la aynı öğünün pahalı kopyası o odada sunulmaz, "Kahvaltı dahil" etiketi yalnız bütün seçenekler
// kahvaltılıysa; teklif ve kayıt etkin tipi taşır; panel detayı "Pansiyon" satırını gösterir. Başka otel görünmez.
public sealed class BoardTypeHttpTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PanelFormGuestSearchQuoteAndDetailCarryTheBoard()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "board-a");
        var other = await SeedAsync(host, "board-b");
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);

        // Panel: %0 + pansiyon tipi kabul edilir; not kaydedilir.
        using (var created = await IsolatedSaasHost.PostAsync(owner, "/Admin/Prices", "/Admin/RatePlan/Create", new()
        {
            ["Name"] = "Yarım Pansiyon", ["AdjustmentPercent"] = "30", ["BoardType"] = "HalfBoard",
            ["IncludesNote"] = "Akşam yemeği 19:00", ["IsActive"] = "true", ["SortOrder"] = "1"
        }))
            Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
        using (var created = await IsolatedSaasHost.PostAsync(owner, "/Admin/Prices", "/Admin/RatePlan/Create", new()
        {
            ["Name"] = "Kahvaltılı", ["AdjustmentPercent"] = "15", ["BoardType"] = "BedAndBreakfast", ["IsActive"] = "true", ["SortOrder"] = "2"
        }))
            Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
        int half, bb;
        await using (var scope = await ScopeAsync(host, hotel.Id))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var plans = await db.RatePlans.AsNoTracking().OrderBy(p => p.SortOrder).ToListAsync();
            Assert.Equal(new BoardType?[] { BoardType.HalfBoard, BoardType.BedAndBreakfast }, plans.Select(p => p.BoardType));
            Assert.Equal("Akşam yemeği 19:00", plans[0].IncludesNote);
            half = plans[0].Id; bb = plans[1].Id;
        }
        var index = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/Prices"));
        Assert.Contains("name=\"BoardType\"", index);
        Assert.Contains("value=\"HalfBoard\" selected", index);
        Assert.Contains("Akşam yemeği 19:00", index);
        Assert.Contains("odada bu plan gösterilmez", index);   // kahvaltılı odada "Kahvaltılı +%15" uyarısı

        // Misafir araması.
        using var guest = host.Client(hotel.Host);
        var day = DateTime.Today.AddDays(30);
        var search = await JsonAsync(guest, $"/Reservation/SearchRooms?checkIn={day:yyyy-MM-dd}&checkOut={day.AddDays(2):yyyy-MM-dd}&guestCount=2");
        var cards = search.GetProperty("singleRooms").EnumerateArray().ToDictionary(c => c.GetProperty("id").GetInt32());
        var withBreakfast = cards[hotel.BreakfastRoom];
        var plain = cards[hotel.PlainRoom];
        int[] Offered(JsonElement card) => card.GetProperty("planPrices").EnumerateArray().Select(p => p.GetProperty("id").GetInt32()).ToArray();
        Assert.Equal(new[] { half }, Offered(withBreakfast));                 // "Kahvaltılı +%15" gizli
        Assert.Equal(new[] { half, bb }, Offered(plain));
        Assert.True(withBreakfast.GetProperty("includesBreakfast").GetBoolean());   // B&B + Yarım Pansiyon
        Assert.False(plain.GetProperty("includesBreakfast").GetBoolean());          // Standart Sadece Oda
        Assert.True(plain.GetProperty("breakfastOption").GetBoolean());
        Assert.Equal("bed_and_breakfast", withBreakfast.GetProperty("standardBoard").GetString());
        Assert.Equal("room_only", plain.GetProperty("standardBoard").GetString());
        var halfPlan = search.GetProperty("ratePlans").EnumerateArray().Single(p => p.GetProperty("id").GetInt32() == half);
        Assert.Equal("half_board", halfPlan.GetProperty("board").GetString());
        Assert.Equal("Akşam yemeği 19:00", halfPlan.GetProperty("note").GetString());
        Assert.Equal(5, search.GetProperty("boardNames").EnumerateObject().Count());
        Assert.Equal("Kahvaltı ve akşam yemeği", search.GetProperty("boardDescriptions").GetProperty("half_board").GetString());

        // Teklif ve kayıt (sunucu gizli planı misafire reddeder).
        var quote = await PostJsonAsync(guest, "/Reservation/Quote", hotel.PlainRoom, day, half);
        Assert.True(quote.GetProperty("success").GetBoolean(), quote.ToString());
        Assert.Equal("half_board", quote.GetProperty("rooms")[0].GetProperty("board").GetString());
        // Koşul özetinde plan adı öğün kapsamıyla: "Fiyat seçeneği: Yarım Pansiyon (Kahvaltı ve akşam yemeği)".
        Assert.StartsWith("Fiyat seçeneği: Yarım Pansiyon (Kahvaltı ve akşam yemeği)", quote.GetProperty("policyText").GetString());
        var hidden = await PostJsonAsync(guest, "/Reservation/Quote", hotel.BreakfastRoom, day, bb);
        Assert.False(hidden.GetProperty("success").GetBoolean());

        // Panel Yeni Rezervasyon: Standart seçeneği seçili odanın pansiyonunu taşır.
        var createPlain = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner,
            $"/Admin/ReservationManagement/Create?roomId={hotel.PlainRoom}&checkIn={day:yyyy-MM-dd}&checkOut={day.AddDays(2):yyyy-MM-dd}"));
        Assert.Contains(">Standart · Sadece Oda</option>", createPlain);
        Assert.Contains($"data-breakfast-rooms=\"{hotel.BreakfastRoom}\"", createPlain);
        var createBreakfast = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner,
            $"/Admin/ReservationManagement/Create?roomId={hotel.BreakfastRoom}&checkIn={day:yyyy-MM-dd}&checkOut={day.AddDays(2):yyyy-MM-dd}"));
        Assert.Contains(">Standart · Oda + Kahvaltı</option>", createBreakfast);

        // Panel teklifi pansiyon adını, detay "Pansiyon" satırını gösterir.
        var panelQuote = await JsonAsync(owner, $"/Admin/ReservationManagement/CalculatePrice?roomId={hotel.PlainRoom}" +
            $"&checkIn={day:yyyy-MM-dd}&checkOut={day.AddDays(2):yyyy-MM-dd}&guestCount=2&ratePlanId={half}");
        Assert.Equal("Yarım Pansiyon — Kahvaltı ve akşam yemeği", panelQuote.GetProperty("boardName").GetString());
        int reservationId;
        await using (var scope = await ScopeAsync(host, hotel.Id))
        {
            var (ok, error, id) = await scope.ServiceProvider.GetRequiredService<IReservationService>().CreateReservationAsync(new()
            {
                RoomId = hotel.PlainRoom, CheckInDate = day, CheckOutDate = day.AddDays(2), GuestName = "Board Guest",
                GuestPhone = "5551112233", GuestCount = 2, RatePlanId = half
            });
            Assert.True(ok, error);
            reservationId = id!.Value;
            Assert.Equal(BoardType.HalfBoard, (await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>()
                .Reservations.AsNoTracking().SingleAsync(r => r.Id == reservationId)).BoardType);
        }
        var detail = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, $"/Admin/ReservationManagement/Detail/{reservationId}"));
        // Plan ve pansiyon tek "Fiyat planı" satırında; plan adı pansiyon adıyla aynı olduğu için bir kez yazılır.
        Assert.Contains("id=\"ratePlanRow\"", detail);
        Assert.DoesNotContain("id=\"boardRow\"", detail);
        Assert.Contains("<span data-rate-plan-line>Yarım Pansiyon</span>", detail);
        Assert.Contains("Kahvaltı ve akşam yemeği", detail);

        // Başka otel bu planları görmez.
        using var otherGuest = host.Client(other.Host);
        var otherSearch = await JsonAsync(otherGuest, $"/Reservation/SearchRooms?checkIn={day:yyyy-MM-dd}&checkOut={day.AddDays(2):yyyy-MM-dd}&guestCount=2");
        Assert.Empty(otherSearch.GetProperty("ratePlans").EnumerateArray());
    }

    private sealed record BoardHotel(Guid Id, string Host, string Email, int BreakfastRoom, int PlainRoom);

    private static async Task<AsyncServiceScope> ScopeAsync(IsolatedSaasHost host, Guid tenant)
    {
        var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(tenant);
        return scope;
    }

    private static async Task<JsonElement> JsonAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static async Task<JsonElement> PostJsonAsync(HttpClient client, string url, int roomId, DateTime day, int planId)
    {
        var page = await IsolatedSaasHost.PageAsync(client, "/Reservation/Create");
        using var response = await client.PostAsync(url, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = IsolatedSaasHost.Input(page, "__RequestVerificationToken"),
            ["CheckInDate"] = day.ToString("yyyy-MM-dd"), ["CheckOutDate"] = day.AddDays(2).ToString("yyyy-MM-dd"),
            ["RoomId"] = roomId.ToString(), ["GuestCount"] = "2", ["ChildCount"] = "0", ["RatePlanId"] = planId.ToString()
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static async Task<BoardHotel> SeedAsync(IsolatedSaasHost host, string slug)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var email = slug + "@example.test";
        var result = await sp.GetRequiredService<TenantOnboardingService>().CreateAsync(slug, "Synthetic " + slug,
            email, IsolatedSaasHost.Password, "Synthetic Owner");
        var catalog = sp.GetRequiredService<TenantCatalogService>();
        var domain = await catalog.AddDomainAsync(result.Tenant.Id, slug + ".localhost");
        await catalog.VerifyDomainAsync(result.Tenant.Id, domain.Id);
        await catalog.SetActiveAsync(result.Tenant.Id, true);
        await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(result.Tenant.Id);
        await sp.GetRequiredService<ISiteSettingService>().SetValueAsync("setup_completed", "true");
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var breakfast = new Room { RoomCode = "101", Name = "Breakfast Room", IsActive = true, Capacity = 2, BaseGuestCount = 2, BasePrice = 1000, PriceIncludesBreakfast = true };
        var plain = new Room { RoomCode = "102", Name = "Plain Room", IsActive = true, Capacity = 2, BaseGuestCount = 2, BasePrice = 1000 };
        db.Rooms.AddRange(breakfast, plain);
        await db.SaveChangesAsync();
        return new BoardHotel(result.Tenant.Id, domain.Host, email, breakfast.Id, plain.Id);
    }
}
