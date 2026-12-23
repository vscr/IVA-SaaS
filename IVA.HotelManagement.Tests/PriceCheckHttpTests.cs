using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 22.11.2026 — fiyat sadeleştirme 2. aşama, "Fiyatı dene" gerçek HTTP hattında (PostgreSQL): panel sonucu misafir sitesinin
// /Room/StayQuote toplamıyla aynı, kırılım sezon adını ve ekstra kişiyi gösterir, kapalı gün misafirin nedeniyle döner, başka
// otelin odası seçilemez ve hiçbir şey yazılmaz.
// 23.11.2026: "Fiyatı dene" Fiyatlar sayfasının 4. bölümü (/Admin/Prices#dene); eski adres sorguyu koruyarak oraya yönlenir.
public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PriceCheckMatchesTheGuestQuoteAndWritesNothing()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "price-check-a");
        var b = await HotelAsync(host, "price-check-b");
        var checkIn = Day;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var room = await db.Rooms.SingleAsync(r => r.Id == a.Room);
            room.Capacity = 3; room.ExtraGuestPrice = 150;
            db.RoomPricings.Add(new RoomPricing { RoomId = a.Room, StartDate = checkIn.AddDays(1), EndDate = checkIn.AddDays(1), Price = 1800, SeasonName = "Bayram" });
            db.BlockedDates.Add(new BlockedDate { RoomId = a.Room, StartDate = checkIn.AddDays(10), EndDate = checkIn.AddDays(11), Source = "Manual" });
            await db.SaveChangesAsync();
        }
        async Task<(int Reservations, int Pricings, int Blocks)> CountsAsync()
        {
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            return (await db.Reservations.CountAsync(), await db.RoomPricings.CountAsync(), await db.BlockedDates.CountAsync());
        }
        var before = await CountsAsync();
        string Iso(DateTime d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        using var owner = host.Client(a.Host);
        await IsolatedSaasHost.LoginAsync(owner, a.Email);
        using var guest = host.Client(a.Host);

        // Bölüm sonuçsuz gelir; GET formu bu sayfaya döner.
        var empty = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/Prices"));
        Assert.Contains("<section class=\"prices-section prices-check\" id=\"dene\"", empty);
        Assert.Contains("action=\"/Admin/Prices#dene\"", empty);
        Assert.DoesNotContain("data-price-check-result", empty);

        // Eski adres sorguyla birlikte yönlenir.
        var query = $"?target=r{a.Room}&checkIn={Iso(checkIn)}&nights=3&adults=3";
        using (var moved = await owner.GetAsync("/Admin/RoomManagement/Pricing" + query))
        {
            Assert.Equal(HttpStatusCode.Redirect, moved.StatusCode);
            Assert.Equal("/Admin/Prices" + query + "#dene", moved.Headers.Location!.OriginalString);
        }
        var html = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/Prices" + query));
        using var quote = JsonDocument.Parse(await guest.GetStringAsync(
            $"/Room/StayQuote?roomId={a.Room}&checkIn={Iso(checkIn)}&checkOut={Iso(checkIn.AddDays(3))}&guests=3"));
        Assert.True(quote.RootElement.GetProperty("success").GetBoolean(), quote.RootElement.ToString());
        var total = quote.RootElement.GetProperty("total").GetDecimal();
        Assert.Equal(1000m + 1800m + 1000m + 3 * 150m, total);

        var result = Regex.Match(html, "<div class=\"price-check-result\"[\\s\\S]*?</dl>").Value;
        Assert.Contains("data-price-check-result=\"ok\"", result);
        Assert.Contains($"<dd data-price-check-total><strong>{MoneyFormat.N2(total)} ₺</strong></dd>", result);
        Assert.Contains($"<dd data-price-check-per-night>{MoneyFormat.N2(decimal.Round(total / 3, 2))} ₺</dd>", result);
        Assert.Contains("sezon fiyatı: Bayram", result);
        Assert.Contains("1 kişi × 150,00 ₺ × 3 gece = 450,00 ₺", result);
        Assert.Contains("Standart · fark yok", result);

        // Kapalı gün: misafirin göreceği neden; başka otelin odası seçilemez.
        html = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner,
            $"/Admin/Prices?target=r{a.Room}&checkIn={Iso(checkIn.AddDays(10))}&nights=1&adults=2"));
        Assert.Contains("data-price-check-result=\"fail\"", html);
        Assert.Contains("Misafir bu seçimle rezervasyon yapamaz: <strong>Seçilen tarihler için bu oda müsait değildir.</strong>", html);
        html = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner,
            $"/Admin/Prices?target=r{b.Room}&checkIn={Iso(checkIn)}&nights=1&adults=2"));
        Assert.Contains("<strong>Oda tipi ya da oda seçin.</strong>", html);

        Assert.Equal(before, await CountsAsync());
    }
}
