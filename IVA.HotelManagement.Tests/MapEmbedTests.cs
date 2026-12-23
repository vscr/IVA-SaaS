using IVA.HotelManagement.Core.Helpers;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 25.09.2026: Panelde harita için Google Maps iframe kodu yapıştırılıyor. HTML saklanmamalı;
// yalnızca doğrulanmış Google embed adresi kaydedilmeli (depolanmış XSS ve başka siteyi
// iframe'e gömme riski).
public sealed class MapEmbedTests
{
    private const string GoogleIframe =
        "<iframe src=\"https://www.google.com/maps/embed?pb=!1m18!1m12!1m3!1d3124.5!2d27.1428!3d38.4237!2m3!1f0!2f0!3f0&amp;hl=tr\" " +
        "width=\"600\" height=\"450\" style=\"border:0;\" allowfullscreen=\"\" loading=\"lazy\" " +
        "referrerpolicy=\"no-referrer-when-downgrade\"></iframe>";

    [Fact]
    public void Iframe_kodundan_yalnizca_src_alinir_ve_amp_cozulur()
    {
        Assert.True(MapEmbed.TryNormalize(GoogleIframe, out var url, out var error));
        Assert.Null(error);
        Assert.Equal("https://www.google.com/maps/embed?pb=!1m18!1m12!1m3!1d3124.5!2d27.1428!3d38.4237!2m3!1f0!2f0!3f0&hl=tr", url);
    }

    [Fact]
    public void Tek_tirnakli_iframe_de_okunur()
    {
        var html = "<iframe width='600' src='https://www.google.com/maps/embed?pb=abc'></iframe>";
        Assert.True(MapEmbed.TryNormalize(html, out var url, out _));
        Assert.Equal("https://www.google.com/maps/embed?pb=abc", url);
    }

    [Fact]
    public void Duz_embed_adresi_kabul_edilir_kayitli_deger_geri_kaydedilebilir()
    {
        Assert.True(MapEmbed.TryNormalize("  https://www.google.com/maps/embed?pb=abc  ", out var url, out _));
        Assert.Equal("https://www.google.com/maps/embed?pb=abc", url);

        Assert.True(MapEmbed.TryNormalize("https://maps.google.com/maps?q=Izmir&output=embed", out var legacy, out _));
        Assert.Equal("https://maps.google.com/maps?q=Izmir&output=embed", legacy);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Bos_girdi_haritayi_kaldirir(string? input)
    {
        Assert.True(MapEmbed.TryNormalize(input, out var url, out var error));
        Assert.Null(url);
        Assert.Null(error);
    }

    [Theory]
    [InlineData("<iframe src=\"https://evil.example/maps/embed?pb=x\"></iframe>")]         // Google değil
    [InlineData("<iframe src=\"https://www.google.com.evil.example/maps/embed\"></iframe>")] // benzer alan adı
    [InlineData("<iframe src=\"http://www.google.com/maps/embed?pb=x\"></iframe>")]         // https değil
    [InlineData("<iframe src=\"javascript:alert(1)\"></iframe>")]
    [InlineData("<iframe src=\"https://www.google.com/search?q=x\"></iframe>")]             // embed değil
    [InlineData("<script>alert(1)</script>")]                                               // iframe değil
    [InlineData("<iframe width=\"600\"></iframe>")]                                         // src yok
    [InlineData("https://maps.app.goo.gl/AbCdEf123")]                                       // paylaşım bağlantısı
    [InlineData("https://www.google.com/maps/place/Izmir")]                                 // embed değil
    [InlineData("https://user@www.google.com/maps/embed?pb=x")]
    public void Gecersiz_girdi_reddedilir_ve_aciklama_doner(string input)
    {
        Assert.False(MapEmbed.TryNormalize(input, out var url, out var error));
        Assert.Null(url);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Haritada_ac_baglantisi_embed_koordinatlarindan_kurulur()
    {
        var open = MapEmbed.OpenUrlFor("https://www.google.com/maps/embed?pb=!2d27.1428!3d38.4237", "Alsancak");
        Assert.Equal("https://www.google.com/maps/search/?api=1&query=38.4237%2C27.1428", open);
    }

    [Fact]
    public void Koordinat_yoksa_q_sonra_adres_kullanilir()
    {
        Assert.Equal("https://www.google.com/maps/search/?api=1&query=Kordon%20Izmir",
            MapEmbed.OpenUrlFor("https://maps.google.com/maps?q=Kordon+Izmir&output=embed", "Alsancak"));
        Assert.Equal("https://www.google.com/maps/search/?api=1&query=Alsancak",
            MapEmbed.OpenUrlFor("https://www.google.com/maps/embed?pb=xyz", "Alsancak"));
    }

    [Fact]
    public void Eski_paylasim_baglantisi_iframe_olmaz_ama_acma_baglantisi_olarak_kalir()
    {
        const string share = "https://maps.app.goo.gl/AbCdEf123";

        Assert.Equal("https://maps.google.com/maps?q=Alsancak%20Izmir&output=embed",
            MapEmbed.EmbedUrlFor(share, "Alsancak Izmir"));
        Assert.Null(MapEmbed.EmbedUrlFor(share, null));          // adres de yoksa harita basılmaz
        Assert.Equal(share, MapEmbed.OpenUrlFor(share, null));
    }

    [Fact]
    public void Ayar_bossa_harita_ve_baglanti_yok()
    {
        Assert.Null(MapEmbed.EmbedUrlFor("", "Alsancak"));
        Assert.Null(MapEmbed.OpenUrlFor(null, "Alsancak"));
    }
}
