using Microsoft.AspNetCore.Html;

namespace IVA.HotelManagement.Web.Helpers;

/// <summary>
/// Heritage: bölüm başlığının son kelimesini vurgu renginde basar ("Konforunuz İçin <em>Tasarlandı</em>").
/// Başlıklar çeviri tablosundan ya da panelden geldiği için vurgu son kelimeye uygulanır; tek kelimelik
/// başlıkta vurgu yoktur. Metin parçaları sayfanın kodlayıcısıyla kodlanır; yalnız span etiketi ham eklenir.
/// </summary>
public static class TitleAccent
{
    public static IHtmlContent Render(string? title)
    {
        var text = (title ?? string.Empty).Trim();
        var builder = new HtmlContentBuilder();
        var split = text.LastIndexOf(' ');
        if (split <= 0)
            return builder.Append(text);

        return builder
            .Append(text[..split])
            .AppendHtml(" <span class=\"title-accent\">")
            .Append(text[(split + 1)..])
            .AppendHtml("</span>");
    }
}
