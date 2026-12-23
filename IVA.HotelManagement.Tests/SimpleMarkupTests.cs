using IVA.HotelManagement.Core.Helpers;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 24.09.2026: Panelden girilen serbest metnin HTML'e çevrimi. En kritik kural:
// HAM HTML GEÇMEZ. Önceki hali "metinde '<' varsa olduğu gibi bas" diyordu; aynı çevirici
// CMS sayfalarında da kullanılacağı için bu kapı kapatıldı (depolanmış XSS riski).
public sealed class SimpleMarkupTests
{
    // ===== GÜVENLİK =====

    [Theory]
    [InlineData("<script>alert('xss')</script>")]
    [InlineData("<img src=x onerror=alert(1)>")]
    [InlineData("<iframe src=\"https://kotu.example\"></iframe>")]
    [InlineData("<svg/onload=alert(1)>")]
    [InlineData("<a href=\"javascript:alert(1)\">tıkla</a>")]
    [InlineData("<div onclick=\"alert(1)\">metin</div>")]
    [InlineData("<style>body{display:none}</style>")]
    public void Ham_Html_Cikisa_Gecmez(string girdi)
    {
        var html = SimpleMarkup.ToHtml(girdi);

        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<iframe", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<svg", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<style", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onerror", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onload", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onclick", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Script_Icerigi_Metin_Olarak_Bile_Kalmaz()
    {
        var html = SimpleMarkup.ToHtml("Merhaba\n<script>calisanKotuKod()</script>\nDünya");

        Assert.DoesNotContain("calisanKotuKod", html);
        Assert.Contains("Merhaba", html);
        Assert.Contains("Dünya", html);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html;base64,PHNjcmlwdD4=")]
    [InlineData("//kotu.example/yol")]
    [InlineData("/\\kotu.example")]
    [InlineData("vbscript:msgbox(1)")]
    public void Guvensiz_Bağlanti_Baglanti_Olmaz(string url)
    {
        var html = SimpleMarkup.ToHtml($"[tıkla]({url})");

        Assert.DoesNotContain("<a ", html);
        Assert.Contains("tıkla", html);   // metin kaybolmaz, sadece bağlantılaşmaz
    }

    [Fact]
    public void Tirnak_Ve_Ozel_Karakterler_Kodlanir()
    {
        var html = SimpleMarkup.ToHtml("Fiyat \"özel\" & <b>kalın değil</b> 'tek tırnak'");

        Assert.Contains("&quot;", html);
        Assert.Contains("&amp;", html);
        Assert.Contains("&#39;", html);
    }

    // ===== BİÇİMLENDİRME =====

    [Fact]
    public void Basliklar_Seviyeye_Gore_Basilir()
    {
        var html = SimpleMarkup.ToHtml("## Bir\n### İki\n#### Üç");

        Assert.Contains("<h2 class=\"markup-heading\">Bir</h2>", html);
        Assert.Contains("<h3 class=\"markup-heading\">İki</h3>", html);
        Assert.Contains("<h4 class=\"markup-heading\">Üç</h4>", html);
    }

    [Fact]
    public void Sirasiz_Liste_Tek_Ul_Icinde_Toplanir()
    {
        var html = SimpleMarkup.ToHtml("- bir\n- iki\n- üç");

        Assert.Equal("<ul><li>bir</li><li>iki</li><li>üç</li></ul>", html);
    }

    [Fact]
    public void Sirali_Liste_Ol_Olur()
    {
        var html = SimpleMarkup.ToHtml("1. bir\n2. iki");

        Assert.Equal("<ol><li>bir</li><li>iki</li></ol>", html);
    }

    [Fact]
    public void Bos_Satir_Listeyi_Kapatir()
    {
        var html = SimpleMarkup.ToHtml("- bir\n\nParagraf");

        Assert.Equal("<ul><li>bir</li></ul><p>Paragraf</p>", html);
    }

    [Fact]
    public void Kalin_Ve_Egik_Isaretleme_Calisir()
    {
        var html = SimpleMarkup.ToHtml("**kalın** ve *eğik*");

        Assert.Contains("<strong>kalın</strong>", html);
        Assert.Contains("<em>eğik</em>", html);
    }

    [Theory]
    [InlineData("https://ornek.test/yol", true)]
    [InlineData("http://ornek.test", true)]
    [InlineData("mailto:bilgi@ornek.test", false)]
    [InlineData("/Room", false)]
    public void Guvenli_Baglanti_Uretilir(string url, bool yeniSekmede)
    {
        var html = SimpleMarkup.ToHtml($"[bağlantı]({url})");

        Assert.Contains($"href=\"{url}\"", html);
        Assert.Contains(">bağlantı</a>", html);

        // Dış bağlantılar yeni sekmede ve referrer sızdırmadan açılır
        Assert.Equal(yeniSekmede, html.Contains("rel=\"noopener noreferrer\""));
    }

    [Fact]
    public void Yatay_Cizgi_Ve_Paragraflar()
    {
        var html = SimpleMarkup.ToHtml("Üst\n---\nAlt");

        Assert.Equal("<p>Üst</p><hr class=\"markup-rule\" /><p>Alt</p>", html);
    }

    [Fact]
    public void Bos_Metin_Bos_Doner()
    {
        Assert.Equal("", SimpleMarkup.ToHtml(null));
        Assert.Equal("", SimpleMarkup.ToHtml("   \n  "));
    }

    // ===== YAPIŞTIRILAN HTML =====

    [Fact]
    public void Yapistirilan_Biçimlendirme_Etiketleri_Isaretlemeye_Cevrilir()
    {
        // Panele Word/eski siteden yapıştırılan HTML tamamen atılmaz, karşılığına çevrilir.
        var html = SimpleMarkup.ToHtml(
            "<h2>Başlık</h2><p>Bir <strong>kalın</strong> paragraf.</p><ul><li>madde</li></ul>");

        Assert.Contains("<h2 class=\"markup-heading\">Başlık</h2>", html);
        Assert.Contains("<strong>kalın</strong>", html);
        Assert.Contains("<li>madde</li>", html);
    }

    [Fact]
    public void Yapistirilan_Html_Varliklari_Cozulur()
    {
        var html = SimpleMarkup.ToHtml("<p>Ü&uuml;n &amp; K&ouml;y</p>");

        Assert.Contains("Üün", html);
        Assert.Contains("&amp;", html);      // görsel olarak "&", HTML'de kodlanmış
        Assert.Contains("Köy", html);
    }

    [Fact]
    public void Etiket_Icindeki_Baglanti_Metni_Korunur_Ama_Baglanti_Olmaz()
    {
        var html = SimpleMarkup.ToHtml("<a href=\"https://ornek.test\">Sitemiz</a>");

        Assert.Contains("Sitemiz", html);
        Assert.DoesNotContain("<a ", html);   // etiket atıldı; bağlantı istiyorsa [metin](url) yazacak
    }

    [Fact]
    public void Yasal_Metin_Deseni_Bozulmadan_Cevrilir()
    {
        // LegalController'ın ürettiği varsayılan taslak biçimi
        var kaynak = "## 1. Taraflar\n\n**SATICI:**\nTicari Ünvan: Örnek A.Ş.\n\n## 2. Konu\n\nMetin.";
        var html = SimpleMarkup.ToHtml(kaynak);

        Assert.Contains("<h2 class=\"markup-heading\">1. Taraflar</h2>", html);
        Assert.Contains("<strong>SATICI:</strong>", html);
        Assert.Contains("Ticari Ünvan: Örnek A.Ş.", html);
        Assert.Contains("<h2 class=\"markup-heading\">2. Konu</h2>", html);
    }

    // ===== PARAGRAF BİRLEŞTİRME =====

    [Fact]
    public void Art_Arda_Satirlar_Tek_Paragrafta_Satir_Sonuyla_Birlesir()
    {
        // Yazar Enter'a bastıysa satır sonu ister; ama her satır ayrı paragraf olursa
        // metin paragraf boşluklarıyla dağılıyordu (şirket bilgi bloğu, adres vb.).
        var html = SimpleMarkup.ToHtml("Ticari Ünvan: Örnek A.Ş.\nAdres: Vadi Cad. 1\nTelefon: 0 000 000 00 00");

        Assert.Equal(
            "<p>Ticari Ünvan: Örnek A.Ş.<br />Adres: Vadi Cad. 1<br />Telefon: 0 000 000 00 00</p>",
            html);
    }

    [Fact]
    public void Bos_Satir_Yeni_Paragraf_Baslatir()
    {
        var html = SimpleMarkup.ToHtml("Birinci paragraf.\n\nİkinci paragraf.");

        Assert.Equal("<p>Birinci paragraf.</p><p>İkinci paragraf.</p>", html);
    }

    [Fact]
    public void Baslik_Ve_Liste_Acik_Paragrafi_Kapatir()
    {
        var html = SimpleMarkup.ToHtml("Giriş cümlesi.\n## Başlık\nMetin.\n- madde\nSon.");

        Assert.Equal(
            "<p>Giriş cümlesi.</p>" +
            "<h2 class=\"markup-heading\">Başlık</h2>" +
            "<p>Metin.</p>" +
            "<ul><li>madde</li></ul>" +
            "<p>Son.</p>",
            html);
    }
}
