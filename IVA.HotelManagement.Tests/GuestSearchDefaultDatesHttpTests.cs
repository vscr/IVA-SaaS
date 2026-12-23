extern alias WebHost;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Misafir sitesi: rezervasyon sihirbazı ve ana sayfa arama kutusu, adreste tarih yoksa otelin BUGÜNÜ ve ertesi günle
// açılır. "Bugün" otelin saat dilimindedir, sunucunun UTC tarihi değil. Adresteki geçerli tarih her zaman kazanır.
public sealed class GuestSearchDefaultDatesHttpTests
{
    // UTC+14: günün 14 saatinde takvim tarihi UTC'den bir gün ileridedir; sunucu tarihi kullanılsaydı test yakalardı.
    private const string FarEastZone = "Pacific/Kiritimati";

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task WizardAndHomeSearchDefaultToHotelTodayAndTomorrowButQueryDatesWin()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "default-dates", FarEastZone);
        using var guest = host.Client(hotel.Host);

        var before = HotelToday(FarEastZone);
        var wizard = await IsolatedSaasHost.PageAsync(guest, "/Reservation/Create");
        var home = await IsolatedSaasHost.PageAsync(guest, "/");
        var after = HotelToday(FarEastZone);

        var checkIn = IsolatedSaasHost.Input(wizard, "CheckInDate");
        Assert.Contains(checkIn, new[] { Iso(before), Iso(after) });
        Assert.Equal(Iso(Parse(checkIn).AddDays(1)), IsolatedSaasHost.Input(wizard, "CheckOutDate"));
        // Tarih dolu gelse de kişi sayısı seçilmeden arama kendiliğinden başlamaz (yalnız tam arama ön dolumu başlatır).
        Assert.False(IsolatedSaasHost.WizardConfig(wizard).GetProperty("autoSearch").GetBoolean());

        var heroIn = HeroValue(home, "heroCheckIn");
        Assert.Contains(heroIn, new[] { Iso(before), Iso(after) });
        Assert.Equal(Iso(Parse(heroIn).AddDays(1)), HeroValue(home, "heroCheckOut"));

        // Adreste geçerli tarih gelirse o kazanır.
        var stayIn = Iso(after.AddDays(20));
        var stayOut = Iso(after.AddDays(23));
        var prefilled = await IsolatedSaasHost.PageAsync(guest, $"/Reservation/Create?checkIn={stayIn}&checkOut={stayOut}&guests=2");
        Assert.Equal(stayIn, IsolatedSaasHost.Input(prefilled, "CheckInDate"));
        Assert.Equal(stayOut, IsolatedSaasHost.Input(prefilled, "CheckOutDate"));
        Assert.True(IsolatedSaasHost.WizardConfig(prefilled).GetProperty("autoSearch").GetBoolean());

        // Geçmiş tarih kuralı değişmedi: geçmiş tarih yok sayılır, varsayılan otelin bugünü olur.
        var past = await IsolatedSaasHost.PageAsync(guest, "/Reservation/Create?checkIn=2020-01-01&checkOut=2020-01-03");
        Assert.Contains(IsolatedSaasHost.Input(past, "CheckInDate"), new[] { Iso(before), Iso(after), Iso(HotelToday(FarEastZone)) });
    }

    private static DateTime HotelToday(string zone) => TenantTimeZone.NowIn(zone).Date;
    private static string Iso(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static DateTime Parse(string iso) => DateTime.ParseExact(iso, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string HeroValue(string html, string id)
    {
        var tag = Regex.Matches(html, "<input\\b[^>]*>", RegexOptions.IgnoreCase)
            .Select(m => m.Value).FirstOrDefault(t => t.Contains($"id=\"{id}\"", StringComparison.Ordinal));
        Assert.NotNull(tag);
        return WebUtility.HtmlDecode(Regex.Match(tag, "\\bvalue=\"([^\"]*)\"").Groups[1].Value);
    }

    private static async Task<(Guid Id, string Host)> SeedAsync(IsolatedSaasHost host, string slug, string timeZoneId)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var result = await sp.GetRequiredService<TenantOnboardingService>().CreateAsync(slug, "Synthetic " + slug,
            slug + "@example.test", IsolatedSaasHost.Password, "Synthetic Owner");
        var catalog = sp.GetRequiredService<TenantCatalogService>();
        var domain = await catalog.AddDomainAsync(result.Tenant.Id, slug + ".localhost");
        await catalog.VerifyDomainAsync(result.Tenant.Id, domain.Id);
        await catalog.SetActiveAsync(result.Tenant.Id, true);
        await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(result.Tenant.Id);
        await sp.GetRequiredService<ISiteSettingService>().SetValueAsync("setup_completed", "true");
        var db = sp.GetRequiredService<ApplicationDbContext>();
        db.Rooms.Add(new Room { RoomCode = "101", Name = "Synthetic Room", IsActive = true, Capacity = 2, BaseGuestCount = 2, BasePrice = 1000 });
        (await db.Tenants.SingleAsync(t => t.Id == result.Tenant.Id)).TimeZoneId = timeZoneId;
        await db.SaveChangesAsync();
        return (result.Tenant.Id, domain.Host);
    }
}
