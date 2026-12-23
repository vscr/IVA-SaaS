using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

/// <summary>
/// Oda sayfası P2 (docs/GUEST_ROOM_CARDS.md §6): üstte büyük görsel yok, kapak fotoğrafı bir kez (galerinin ilk görseli);
/// sağ sütunda TEK rezervasyon kutusu (fiyat → takvim → kişi → konaklama/toplam → iptal koşulu → "Rezervasyona geç");
/// kutudaki toplam aynı girdiyle /Room/StayQuote'un toplamı; tarih yokken genel iptal kuralı (somut tarihsiz). Yerel
/// PostgreSQL ile (IVA_RUN_SQL_TESTS=1).
/// </summary>
public sealed class GuestRoomPageHttpTests
{
    private const string Cover = "/uploads/rooms/p2-cover.jpg";

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RoomPageHasNoTopImageAndTheCoverAppearsOnceAsTheFirstGalleryImage()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "room-page-gallery");
        using var guest = host.Client(hotel.Host);

        var page = await PageAsync(guest, $"/Room/Details/{hotel.Room}");
        var main = Regex.Match(page, "<main[\\s\\S]*</main>").Value;
        Assert.NotEmpty(main);

        // Üstteki büyük görsel (eski page-header-bg, 1600×700) ve fotoğraflı başlık bandı yok; başlık düz zeminde.
        Assert.DoesNotContain("page-header-bg", main);
        Assert.DoesNotContain("page-header-image", main);
        Assert.DoesNotContain("data-parallax", main);
        Assert.Contains("class=\"room-title-block\"", main);
        Assert.Matches("<h1 class=\"room-title\">Deniz Bungalovu</h1>", main);
        // Tek bilgi satırı: manzara · yatak · m².
        Assert.Contains("<p class=\"room-subline\">Deniz manzarası · 1 çift kişilik · 32 m²</p>", main);
        // Hero yok: menü baştan dolu (is-solid).
        Assert.Matches("<header[^>]*class=\"site-header is-solid", page);

        // Kapak, panel sırasında ikinci olsa da galerinin ilk görseli; büyük boyutta yalnız bir kez (küçük resim ayrı).
        var coverQuery = "path=" + Uri.EscapeDataString(Cover);
        var images = Regex.Matches(main, "<img\\b[^>]*>").Select(m => m.Value).ToList();
        var first = images.First();
        Assert.Contains("data-rg-main", first);
        Assert.Contains(coverQuery + "&width=1600&height=1000", first);
        Assert.Single(images, i => i.Contains(coverQuery) && !i.Contains("&width=240"));
        Assert.Single(images, i => i.Contains(coverQuery) && i.Contains("&width=240"));
        Assert.DoesNotContain(coverQuery + "&width=1600&height=700", main);

        // Galeri ortak modülün işaretlemesi: gerçek düğmeler ve erişilebilir adlar, "1 / 3".
        Assert.Matches("<button type=\"button\" class=\"rg-open\" data-rg-open aria-label=\"Fotoğrafı tam ekran aç\">", main);
        Assert.Matches("data-rg-step=\"-1\" aria-label=\"Önceki fotoğraf\"", main);
        Assert.Matches("data-rg-step=\"1\" aria-label=\"Sonraki fotoğraf\"", main);
        Assert.Matches("<span class=\"rg-pos\" data-rg-pos aria-live=\"polite\" aria-atomic=\"true\">1 / 3</span>", main);
        Assert.Equal(3, Regex.Matches(main, "<button type=\"button\" class=\"rg-thumb\" data-rg-thumb=").Count);
        Assert.Contains("aria-label=\"Fotoğraf 1 / 3\"", main);
        Assert.Contains("~/js/room-gallery.js".Replace("~", ""), page);
        Assert.DoesNotContain("id=\"lightbox\"", page);
        // Birim adı (LodgingText) breadcrumb'da ve altbilgide metin olarak; nesne adı sayfaya sızmaz (Razor @(...) tuzağı).
        Assert.DoesNotContain("LodgingLabels", page);
        Assert.Contains("<span aria-current=\"page\">Deniz Bungalovu</span>", main);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RoomPageHasOneBookingBoxInOrderAndWithoutDatesShowsTheGeneralRule()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "room-page-box");
        using var guest = host.Client(hotel.Host);

        var page = await PageAsync(guest, $"/Room/Details/{hotel.Room}");

        // Eski iki kutu birleşti: tek kutu, tek takvim, tek ana düğme.
        Assert.Single(Regex.Matches(page, "data-room-book-box"));
        Assert.DoesNotContain("room-booking-card", page);
        Assert.DoesNotContain("room-availability-card", page);
        Assert.Single(Regex.Matches(page, "id=\"availabilityCalendar\""));
        var box = Regex.Match(page, "<div class=\"room-book-box\"[\\s\\S]*?id=\"bookNowBtn\"[\\s\\S]*?</a>").Value;
        Assert.NotEmpty(box);

        // Sıra: fiyat (+ kahvaltı) → takvim → kişi → konaklama/toplam → iptal koşulu → "Rezervasyona geç".
        var order = new[] { "class=\"rbb-price\"", "id=\"availabilityCalendar\"", "class=\"rbb-section rbb-guests\"", "id=\"roomDateSelection\"", "id=\"roomPolicyNote\"", "id=\"bookNowBtn\"" }
            .Select(marker => box.IndexOf(marker, StringComparison.Ordinal)).ToList();
        Assert.DoesNotContain(-1, order);
        Assert.Equal(order.OrderBy(i => i), order);
        Assert.Matches("<span class=\"rbb-price-amount\" data-tl-price=\"1000[.,]?0*\">₺1\\.000</span>", box);
        Assert.Contains("/ gece", box);
        Assert.Contains("Kahvaltı dahil", box);
        Assert.Contains("aria-label=\"Yetişkin sayısını artır\"", box);
        Assert.Contains("aria-label=\"Çocuk sayısını artır\"", box);
        Assert.Matches("<output class=\"rbb-counter-value\" id=\"roomAdultsValue\"[^>]*>2</output>", box);
        Assert.Contains("Rezervasyona geç", box);

        // Tarih yok: genel kural, somut tarih yok; toplam gizli ve tutar basılmamış.
        var note = Regex.Match(box, "id=\"roomPolicyNote\"[\\s\\S]*?</p>").Value;
        Assert.Contains("Girişten 7 gün öncesine kadar ücretsiz iptal.", note);
        Assert.DoesNotMatch(@"\d{1,2}\s+\p{L}+\s+\d{4}", note);
        var total = Regex.Match(box, "<p class=\"rbb-stay-total\" id=\"roomStayTotal\"[^>]*>").Value;
        Assert.Contains("hidden", total);
        Assert.DoesNotContain("data-stay-total=\"", total);
        // Bağlantı oda ve kişiyi taşır; tarih yok.
        Assert.Contains($"href=\"/Reservation/Create?roomId={hotel.Room}&guests=2\"", box);

        // Telefonda ince alt çubuk: aynı bağlantı, gecelik fiyat.
        var bar = Regex.Match(page, "<div class=\"room-book-bar\"[\\s\\S]*?</div>\\s*</div>").Value;
        Assert.Contains("id=\"roomBarBtn\"", bar);
        Assert.Contains($"href=\"/Reservation/Create?roomId={hotel.Room}&guests=2\"", bar);
        Assert.Contains("₺1.000 / gece", bar);

        // Açıklama, olanaklar, ev kuralları ve konum galerinin altında (sol sütun).
        var info = Regex.Match(page, "<div class=\"room-detail-info\">[\\s\\S]*?<div class=\"room-book-bar\"").Value;
        Assert.Contains("Ev kuralları", info);
        Assert.Contains("Konum", info);
        Assert.Contains("Örnek Mah. 1, Fethiye", info);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task BoxTotalAndTermsEqualStayQuoteForTheSameInputAndTheLinkCarriesThem()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "room-page-total");
        await using (var scope = await ScopeAsync(host, hotel.Id))
        {
            // 3–11 yaş gecelik 250 ₺: çocuk ücreti toplamı değiştirir.
            await scope.ServiceProvider.GetRequiredService<ISiteSettingService>().SetValueAsync(ChildPolicy.BandsKey, "2:free;11:fixed:250");
        }
        using var guest = host.Client(hotel.Host);
        var checkIn = DateTime.Today.AddDays(21);
        var checkOut = checkIn.AddDays(3);
        var query = $"checkIn={Iso(checkIn)}&checkOut={Iso(checkOut)}&guests=3";

        foreach (var (extra, children) in new[] { ("", 0), ("&children=2&childAges=5,1", 2) })
        {
            var page = await PageAsync(guest, $"/Room/Details/{hotel.Room}?{query}{extra}");
            var stay = await JsonAsync(guest, $"/Room/StayQuote?roomId={hotel.Room}&{query}{extra}");
            Assert.True(stay.GetProperty("success").GetBoolean(), stay.ToString());

            // Kutudaki toplam = StayQuote'un toplamı (sunucu aynı yoldan basar; JS yalnız günceller).
            var totalTag = Regex.Match(page, "<p class=\"rbb-stay-total\" id=\"roomStayTotal\" data-stay-total=\"([^\"]+)\"[^>]*>([^<]*)</p>");
            Assert.True(totalTag.Success, "kutuda toplam basılmalı");
            Assert.Equal(stay.GetProperty("total").GetDecimal(), decimal.Parse(totalTag.Groups[1].Value, CultureInfo.InvariantCulture));
            Assert.Contains("₺" + stay.GetProperty("total").GetDecimal().ToString("N0", MoneyFormat.Culture), totalTag.Groups[2].Value);
            Assert.Contains(children > 0 ? "3 yetişkin + 2 çocuk için toplam" : "3 yetişkin için toplam", totalTag.Groups[2].Value);
            Assert.Contains("3 " + "gece", Regex.Match(page, "<p class=\"rbb-stay-dates room-date-selection-text\">([^<]*)</p>").Groups[1].Value);

            // İptal koşulu seçilen konaklamanın (son ücretsiz iptal günü girişten: giriş − 7).
            var note = Regex.Match(page, "id=\"roomPolicyNote\"[\\s\\S]*?</p>").Value;
            Assert.Contains(checkIn.AddDays(-7).ToString("d MMMM yyyy", CultureInfo.GetCultureInfo("tr-TR")), note);
            foreach (var line in stay.GetProperty("policyText").GetString()!.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                Assert.Contains(line.Trim(), note);

            // "Rezervasyona geç" sihirbaza aynı odayı, tarihleri, kişileri ve yaşları taşır.
            var href = Regex.Match(page, "<a href=\"([^\"]+)\" class=\"btn rbb-cta\" id=\"bookNowBtn\"").Groups[1].Value;
            Assert.Equal($"/Reservation/Create?roomId={hotel.Room}&{query}{extra}", href);
            var wizard = await PageAsync(guest, href);
            Assert.Contains($"\"preselectedRoomId\":{hotel.Room}", wizard);
            Assert.Contains("\"autoSearch\":true", wizard);
        }

        // Odaya sığmayan kişi sayısında kutu StayQuote'un varsayılanını (2) gösterir; toplam aynı girdiyle StayQuote'unki.
        var capped = await PageAsync(guest, $"/Room/Details/{hotel.Room}?checkIn={Iso(checkIn)}&checkOut={Iso(checkOut)}&guests=9");
        Assert.Matches("<output class=\"rbb-counter-value\" id=\"roomAdultsValue\"[^>]*>2</output>", capped);
        var cappedStay = await JsonAsync(guest, $"/Room/StayQuote?roomId={hotel.Room}&checkIn={Iso(checkIn)}&checkOut={Iso(checkOut)}&guests=9");
        Assert.Equal(2, cappedStay.GetProperty("guestCount").GetInt32());
        Assert.Contains($"data-stay-total=\"{cappedStay.GetProperty("total").GetDecimal().ToString(CultureInfo.InvariantCulture)}\"", capped);
    }

    // ===== YARDIMCILAR =====

    private sealed record Hotel(Guid Id, string Host, int Room);

    private static async Task<Hotel> SeedAsync(IsolatedSaasHost host, string slug)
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
        var settings = sp.GetRequiredService<ISiteSettingService>();
        await settings.SetValueAsync(SitePublication.SetupCompletedKey, "true");
        await settings.SetValueAsync(CancellationPolicySettings.DefaultFreeDaysKey, "7");
        await settings.SetValueAsync(CancellationPolicySettings.DefaultPrepaymentNightsKey, "1");
        await settings.SetValueAsync("contact_address", "Örnek Mah. 1, Fethiye");
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var room = new Room
        {
            RoomCode = "B1", Name = "Deniz Bungalovu", IsActive = true, Capacity = 4, BaseGuestCount = 2, BasePrice = 1000,
            MaxChildren = 2, PriceIncludesBreakfast = true, ViewDescription = "Deniz manzarası", BedLayout = "1 çift kişilik", AreaSqm = 32
        };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        // Kapak panel sırasında ikinci: sayfa yine de onu ilk gösterir (sihirbaz penceresiyle aynı sıra).
        db.RoomImages.AddRange(
            new RoomImage { RoomId = room.Id, FileName = "p2-a.jpg", FilePath = "/uploads/rooms/p2-a.jpg", DisplayOrder = 0 },
            new RoomImage { RoomId = room.Id, FileName = "p2-cover.jpg", FilePath = Cover, DisplayOrder = 1, IsCover = true, AltText = "Kapak" },
            new RoomImage { RoomId = room.Id, FileName = "p2-b.jpg", FilePath = "/uploads/rooms/p2-b.jpg", DisplayOrder = 2 });
        await db.SaveChangesAsync();
        return new Hotel(result.Tenant.Id, domain.Host, room.Id);
    }

    private static async Task<AsyncServiceScope> ScopeAsync(IsolatedSaasHost host, Guid tenant)
    {
        var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(tenant);
        return scope;
    }

    private static async Task<string> PageAsync(HttpClient client, string path) =>
        WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(client, path));

    private static async Task<JsonElement> JsonAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static string Iso(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
