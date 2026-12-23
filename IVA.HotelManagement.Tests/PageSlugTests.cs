extern alias WebHost;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Helpers;
using PageSlugRouteConstraint = WebHost::IVA.HotelManagement.Web.Infrastructure.PageSlugRouteConstraint;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace IVA.HotelManagement.Tests;

// CMS sayfaları kök adreste yayınlanıyor (/hakkimizda). Sayfa adresinin uygulamanın kendi yollarını
// gölgeleyebileceği tek yer burası — testlerin ağırlığı orada.
public sealed class PageSlugTests
{
    [Theory]
    [InlineData("Hakkımızda", "hakkimizda")]
    [InlineData("Ulaşım & Çevre", "ulasim-cevre")]
    [InlineData("  Sıkça Sorulan Sorular  ", "sikca-sorulan-sorular")]
    [InlineData("Otelin Öyküsü (1923)", "otelin-oykusu-1923")]
    [InlineData("İkiz --- Tire", "ikiz-tire")]
    [InlineData("Café Résumé", "cafe-resume")]
    [InlineData("14 Oda", "14-oda")]
    public void Normalize_TurkceVeAksanliMetni_AdreseCevirir(string input, string expected) =>
        Assert.Equal(expected, PageSlug.Normalize(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("!!! ???")]
    public void Normalize_HarfsizGirdi_BosDoner(string? input) =>
        Assert.Equal(string.Empty, PageSlug.Normalize(input));

    [Theory]
    [InlineData("room")]
    [InlineData("Room")]
    [InlineData("admin")]
    [InlineData("platform")]
    [InlineData("setup")]
    [InlineData("hazirlaniyor")]
    [InlineData("api")]
    [InlineData("health")]
    [InlineData("tr")]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("uploads")]
    [InlineData("robots.txt")]
    [InlineData("sitemap.xml")]
    public void SistemYollari_Rezerve(string slug)
    {
        Assert.True(PageSlug.IsReserved(slug));
        Assert.False(PageSlug.IsValid(slug.ToLowerInvariant()));
    }

    [Theory]
    [InlineData("hakkimizda", true)]
    [InlineData("galeri-2026", true)]
    [InlineData("a", true)]
    [InlineData("spa", true)]
    [InlineData("Hakkimizda", false)]      // büyük harf
    [InlineData("hakki mizda", false)]     // boşluk
    [InlineData("-hakkimizda", false)]     // baştaki tire
    [InlineData("hakkimizda-", false)]     // sondaki tire
    [InlineData("hakki--mizda", false)]    // çift tire
    [InlineData("hakki/mizda", false)]     // yol ayracı
    [InlineData("hakkı", false)]           // ASCII dışı
    [InlineData("", false)]
    public void Gecerlilik_Kurallari(string slug, bool expected) =>
        Assert.Equal(expected, PageSlug.IsValid(slug));

    // Yeni bir controller eklendiğinde adı otomatik rezerve olur; bir CMS sayfası onu gölgeleyemez.
    [Fact]
    public void ButunControllerAdlari_BaslangictaRezerveEdilir()
    {
        PageSlugRouteConstraint.ReserveControllerNames();

        var names = typeof(PageSlugRouteConstraint).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(ControllerBase).IsAssignableFrom(t) && t.Name.EndsWith("Controller"))
            .Select(t => t.Name[..^"Controller".Length].ToLowerInvariant())
            .ToList();

        Assert.Contains("seo", names);
        Assert.All(names, name => Assert.False(PageSlug.IsValid(name), name + " sayfa adresi olarak kabul edildi."));
    }

    [Fact]
    public void UretilenAdres_HerZamanGecerliBicimde()
    {
        var inputs = new[]
        {
            "Hakkımızda", "Ulaşım", "Sık Sorulanlar", "Otel & Çevre", "2026 Sezonu",
            "ÇOK BÜYÜK HARFLİ BAŞLIK", "tire--tire", "---", "Ğ Ü Ş İ Ö Ç"
        };

        foreach (var slug in inputs.Select(PageSlug.Normalize).Where(s => s.Length > 0))
            Assert.Matches(new Regex("^[a-z0-9]+(-[a-z0-9]+)*$"), slug);
    }
}
