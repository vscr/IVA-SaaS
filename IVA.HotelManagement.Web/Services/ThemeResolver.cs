using System.Text;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using Microsoft.AspNetCore.Html;

namespace IVA.HotelManagement.Web.Services;

/// <summary>
/// İstek başına bir kez çözülen misafir sitesi teması (docs/THEME_REDESIGN.md §1.3). Değerler katalogla birleştirilir
/// ve yeniden doğrulanır; doğrulama gelmeden önce kaydedilmiş bozuk bir değer siteye ulaşmaz, yalnız o alan
/// temanın varsayılanına düşer ve loglanır. Ayarlar okunamazsa (hata sayfası) varsayılan tema döner.
/// </summary>
public sealed class ThemeResolver(ISiteSettingService settings, ILogger<ThemeResolver> logger)
{
    private ResolvedTheme? _theme;

    public async Task<ResolvedTheme> GetAsync()
    {
        if (_theme != null) return _theme;
        Dictionary<string, string?> values;
        try
        {
            values = await settings.GetAllAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Tema ayarları okunamadı; varsayılan tema kullanılıyor.");
            return ThemeSettings.Resolve(new Dictionary<string, string?>());
        }
        return Resolve(values);
    }

    /// <summary>Ayarlar zaten okunmuşsa (layout) ikinci sorgu yapılmaz.</summary>
    public ResolvedTheme Resolve(IReadOnlyDictionary<string, string?> values)
    {
        if (_theme != null) return _theme;
        var theme = ThemeSettings.Resolve(values);
        if (theme.InvalidKeys.Count > 0)
            logger.LogWarning("Geçersiz tema ayarı temanın varsayılanına düşürüldü: {Keys}", string.Join(", ", theme.InvalidKeys));
        return _theme = theme;
    }
}

/// <summary>Tema değişkenlerinin HTML'e basılması; bütün değerler <see cref="ResolvedTheme"/>'in beyaz listesinden gelir.</summary>
public static class ThemeMarkup
{
    /// <summary><c>&lt;html&gt;</c> öznitelikleri: data-mode, data-theme, data-header, data-hero.</summary>
    public static IHtmlContent HtmlAttributes(ResolvedTheme theme, bool forceDark = false)
    {
        var mode = forceDark ? ThemeCatalog.ModeDark : theme.Mode;
        return new HtmlString(
            $"data-mode=\"{mode}\" data-theme=\"{theme.Id}\" data-header=\"{theme.Layout.Header}\" data-hero=\"{theme.Layout.Hero}\"");
    }

    /// <summary>Tek <c>:root</c> bloğu ve koyu blok (<c>:root[data-mode="dark"]</c>).</summary>
    public static IHtmlContent Variables(ResolvedTheme theme)
    {
        var l = theme.Light;
        var d = theme.Dark;
        var sb = new StringBuilder();
        sb.Append(":root {\n");
        Var(sb, "--iva-primary", l.Primary);
        Var(sb, "--iva-accent", l.Accent);
        Var(sb, "--iva-bg", l.Bg);
        Var(sb, "--iva-surface", l.Surface);
        Var(sb, "--iva-text", l.Text);
        Var(sb, "--iva-text-muted", l.Muted);
        Var(sb, "--iva-border", l.Border);
        Var(sb, "--iva-primary-ink", theme.PrimaryInk);
        Var(sb, "--iva-accent-ink", theme.AccentInk);
        Var(sb, "--iva-accent-text", l.Accent);
        Var(sb, "--iva-font-heading", $"'{theme.HeadingFont}', Georgia, serif");
        Var(sb, "--iva-font-body", $"'{theme.BodyFont}', system-ui, sans-serif");
        Var(sb, "--iva-btn-radius", theme.ButtonRadiusCss);
        Var(sb, "--iva-card-radius", theme.CardRadiusCss);
        sb.Append("}\n:root[data-mode=\"dark\"] {\n");
        Var(sb, "color-scheme", "dark");
        Var(sb, "--iva-bg", d.Bg);
        Var(sb, "--iva-surface", d.Surface);
        Var(sb, "--iva-text", d.Text);
        Var(sb, "--iva-text-muted", d.Muted);
        Var(sb, "--iva-border", d.Border);
        Var(sb, "--iva-dark-deep", d.Deep);
        Var(sb, "--iva-dark-field", d.Field);
        Var(sb, "--iva-accent-text", theme.AccentTextDark);
        sb.Append('}');
        return new HtmlString(sb.ToString());

        static void Var(StringBuilder sb, string name, string value) => sb.Append("    ").Append(name).Append(": ").Append(value).Append(";\n");
    }
}
