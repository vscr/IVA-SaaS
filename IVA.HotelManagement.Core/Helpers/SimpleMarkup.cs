using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace IVA.HotelManagement.Core.Helpers;

// Panelden girilen serbest metni güvenli HTML'e çevirir (yasal sayfalar, CMS sayfaları).
//
// ⚠️ 24.09.2026 — GÜVENLİK KARARI: Bu çevirici HAM HTML KABUL ETMEZ.
// Önceki hali (Views/Legal/Page.cshtml içindeydi) "metinde '<' varsa olduğu gibi bas" diyordu.
// Yasal metinler yalnızca settings.edit yetkisiyle girildiği için yüzey dardı; CMS sayfaları
// aynı çeviriciyi kullanacağı ve içerik girme yetkisi yayılacağı için bu kapı kapatıldı —
// açık kalsaydı içerik yazma yetkisi olan herkes depolanmış XSS yazabilirdi.
//
// Çıktının TAMAMI HtmlEncode edilmiş metinden kurulur; hiçbir kullanıcı karakteri etiket
// olarak geçmez. Yapıştırılan HTML tamamen atılmaz: bilinen biçimlendirme etiketleri önce
// işaretleme karşılığına çevrilir (<br> → satır sonu, <li> → "- ", <strong> → "**"), geri
// kalan her etiket atılır, script/style blokları içeriğiyle birlikte silinir.
//
// Desteklenen işaretleme:
//   ## Başlık / ### Alt başlık / #### Ara başlık
//   - madde          (sırasız liste)
//   1. madde         (sıralı liste)
//   **kalın**  *eğik*
//   [metin](https://... | mailto:... | /site-ici-yol)
//   ---              (yatay çizgi)
//   boş satır        (paragraf ayracı)
public static class SimpleMarkup
{
    private const RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.Singleline;

    // Script/style: etiketiyle birlikte İÇERİĞİ de silinir (metin olarak bile görünmesin).
    private static readonly Regex ScriptOrStyle =
        new(@"<(script|style)\b[^>]*>.*?</\1\s*>", Opts);

    private static readonly Regex AnyTag = new(@"<[^>]*>", Opts);

    private static readonly Regex Bold = new(@"\*\*(.+?)\*\*", RegexOptions.None);
    private static readonly Regex Italic = new(@"(?<!\*)\*(?!\*)(.+?)(?<!\*)\*(?!\*)", RegexOptions.None);
    private static readonly Regex Link = new(@"\[([^\]\n]+)\]\(([^)\s]+)\)", RegexOptions.None);
    private static readonly Regex OrderedItem = new(@"^(\d{1,3})[.)]\s+(.*)$", RegexOptions.None);

    // Bağlantılarda yalnızca bunlara izin var. "javascript:", "data:" ve şemasız garip
    // değerler bağlantıya dönüşmez — metin olarak kalır.
    private static bool IsSafeUrl(string url) =>
        url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
        || url.StartsWith("tel:", StringComparison.OrdinalIgnoreCase)
        // Site içi yol: "//" ve "/\" tarayıcıda protokolsüz dış adrese dönüşebilir — ikisi de dışarıda.
        || (url.StartsWith('/') && !url.StartsWith("//") && !url.StartsWith("/\\"));

    public static string ToHtml(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var source = NormalizePastedHtml(text).Replace("\r\n", "\n").Replace('\r', '\n');

        var html = new StringBuilder();
        var openList = ListKind.None;

        // Art arda gelen düz satırlar TEK paragrafta toplanır, aralarına <br /> girer.
        // Yazar Enter'a bastıysa satır sonu ister (textarea'da sarma yumuşaktır, yeni satır
        // üretmez); ama her satırı ayrı <p> yapmak paragraf boşluğu doğurup metni dağıtıyordu.
        var paragraph = new List<string>();

        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;
            html.Append("<p>").Append(string.Join("<br />", paragraph)).Append("</p>");
            paragraph.Clear();
        }

        void CloseList()
        {
            if (openList == ListKind.Unordered) html.Append("</ul>");
            else if (openList == ListKind.Ordered) html.Append("</ol>");
            openList = ListKind.None;
        }

        void CloseBlocks()
        {
            FlushParagraph();
            CloseList();
        }

        void OpenList(ListKind kind)
        {
            FlushParagraph();
            if (openList == kind) return;
            CloseList();
            html.Append(kind == ListKind.Ordered ? "<ol>" : "<ul>");
            openList = kind;
        }

        foreach (var block in source.Split('\n'))
        {
            var line = block.Trim();

            if (line.Length == 0)
            {
                CloseBlocks();
                continue;
            }

            if (line is "---" or "***" or "___")
            {
                CloseBlocks();
                html.Append("<hr class=\"markup-rule\" />");
                continue;
            }

            // Başlıklar — en uzun işaretten başlayarak kontrol edilir
            var headingLevel = HeadingLevel(line);
            if (headingLevel > 0)
            {
                CloseBlocks();
                var tag = headingLevel switch { 2 => "h2", 3 => "h3", _ => "h4" };
                html.Append($"<{tag} class=\"markup-heading\">")
                    .Append(Inline(line[(headingLevel + 1)..]))
                    .Append($"</{tag}>");
                continue;
            }

            if (line.StartsWith("- ") || line.StartsWith("* ") || line.StartsWith("• "))
            {
                OpenList(ListKind.Unordered);
                html.Append("<li>").Append(Inline(line[2..])).Append("</li>");
                continue;
            }

            var ordered = OrderedItem.Match(line);
            if (ordered.Success)
            {
                OpenList(ListKind.Ordered);
                html.Append("<li>").Append(Inline(ordered.Groups[2].Value)).Append("</li>");
                continue;
            }

            CloseList();
            paragraph.Add(Inline(line));
        }

        CloseBlocks();
        return html.ToString();
    }

    private enum ListKind { None, Unordered, Ordered }

    // ⚠️ WebUtility.HtmlEncode yerine elle kodlama: o, ASCII dışındaki HER karakteri sayısal
    // varlığa çeviriyor (Ü → &#220;). Tarayıcıda doğru görünüyor ama Türkçe/Arapça metin
    // kaynakta okunmaz hale geliyor ve çıktı gereksiz şişiyor. Sayfalar UTF-8 olduğu için
    // yalnızca HTML'de anlam taşıyan beş karakteri kodlamak yeterli ve güvenlidir.
    private static string Encode(string text) => text
        .Replace("&", "&amp;")
        .Replace("<", "&lt;")
        .Replace(">", "&gt;")
        .Replace("\"", "&quot;")
        .Replace("'", "&#39;");

    private static int HeadingLevel(string line)
    {
        if (line.StartsWith("#### ")) return 4;
        if (line.StartsWith("### ")) return 3;
        if (line.StartsWith("## ")) return 2;
        return 0;
    }

    // Satır içi biçimlendirme. ⚠️ SIRA ÖNEMLİ: önce HtmlEncode, sonra etiket üretimi.
    // Böylece kullanıcı metnindeki hiçbir karakter etiket/öznitelik sınırını aşamaz
    // (tırnaklar &quot;/&#39; olarak kodlanmış olur).
    private static string Inline(string text)
    {
        var encoded = Encode(text);

        encoded = Link.Replace(encoded, m =>
        {
            var label = m.Groups[1].Value;
            var url = m.Groups[2].Value;
            if (!IsSafeUrl(WebUtility.HtmlDecode(url)))
                return m.Value;   // güvenli değilse bağlantıya çevirme, metin olarak bırak

            var external = url.StartsWith("http", StringComparison.OrdinalIgnoreCase);
            var extra = external ? " target=\"_blank\" rel=\"noopener noreferrer\"" : "";
            return $"<a href=\"{url}\"{extra}>{label}</a>";
        });

        encoded = Bold.Replace(encoded, "<strong>$1</strong>");
        encoded = Italic.Replace(encoded, "<em>$1</em>");
        return encoded;
    }

    // Yapıştırılan HTML'i işaretlemeye indirger. Beyaz listede olmayan her etiket atılır;
    // script/style içeriğiyle birlikte silinir. Çıktı düz metindir — ToHtml onu yine kodlar.
    private static string NormalizePastedHtml(string text)
    {
        if (text.IndexOf('<') < 0)
            return text;

        var s = ScriptOrStyle.Replace(text, " ");

        s = Regex.Replace(s, @"<br\s*/?>", "\n", Opts);
        s = Regex.Replace(s, @"</(p|div|tr|h[1-6])\s*>", "\n\n", Opts);
        s = Regex.Replace(s, @"<hr\s*/?>", "\n---\n", Opts);
        s = Regex.Replace(s, @"<h1\b[^>]*>", "\n## ", Opts);
        s = Regex.Replace(s, @"<h2\b[^>]*>", "\n## ", Opts);
        s = Regex.Replace(s, @"<h3\b[^>]*>", "\n### ", Opts);
        s = Regex.Replace(s, @"<h([4-6])\b[^>]*>", "\n#### ", Opts);
        s = Regex.Replace(s, @"<li\b[^>]*>", "\n- ", Opts);
        s = Regex.Replace(s, @"</(ul|ol)\s*>", "\n\n", Opts);
        s = Regex.Replace(s, @"</?(strong|b)\s*>", "**", Opts);
        s = Regex.Replace(s, @"</?(em|i)\s*>", "*", Opts);

        // Kalan her etiket atılır (içeriği metin olarak kalır)
        s = AnyTag.Replace(s, "");

        // &amp; &uuml; gibi varlıklar gerçek karaktere döner; ToHtml çıktıyı tekrar kodlayacak.
        s = WebUtility.HtmlDecode(s);

        // Çözümden sonra yeniden beliren etiket benzeri metin (ör. &lt;script&gt;) etiket
        // olarak DEĞİL, metin olarak kalır — ToHtml her şeyi kodladığı için güvenlidir.
        return s;
    }
}
