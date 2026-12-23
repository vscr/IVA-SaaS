extern alias WebHost;

using System.Text.Json;
using IVA.HotelManagement.Core.Helpers;
using ThemeMarkup = WebHost::IVA.HotelManagement.Web.Services.ThemeMarkup;
using Xunit;

namespace IVA.HotelManagement.Tests;

/// <summary>
/// Panel Tema ekranının canlı önizlemesi (15.11.2026): wwwroot/js/theme-preview.js formdaki değerlerden misafir sitesinin
/// değişken bloğunu kurar. Ortak örnek tablosu (js/theme-preview-samples.json) burada sunucunun çıktısıyla, Node'da
/// (js/theme-preview.test.js) JS çıktısıyla karşılaştırılır; ikisi geçince JS bloğu ThemeMarkup.Variables ile birebir aynıdır.
/// </summary>
public sealed class ThemePreviewSamplesTests
{
    private static string Repo => IsolatedSaasHost.FindRepository();

    [Fact]
    public void SharedPreviewSamplesMatchTheServersThemeBlock()
    {
        var path = Path.Combine(Repo, "IVA.HotelManagement.Tests", "js", "theme-preview-samples.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var count = 0;
        var withAccentOnDark = 0;
        foreach (var s in doc.RootElement.EnumerateArray())
        {
            var name = s.GetProperty("name").GetString()!;
            var v = s.GetProperty("values");
            string V(string key) => v.GetProperty(key).GetString()!;
            var settings = new Dictionary<string, string?>
            {
                [ThemeCatalog.KeyPrimary] = V("primary"), [ThemeCatalog.KeyAccent] = V("accent"), [ThemeCatalog.KeyBg] = V("bg"),
                [ThemeCatalog.KeySurface] = V("surface"), [ThemeCatalog.KeyText] = V("text"), [ThemeCatalog.KeyMuted] = V("muted"),
                [ThemeCatalog.KeyBorder] = V("border"), [ThemeCatalog.KeyFontHeading] = V("fontHeading"),
                [ThemeCatalog.KeyFontBody] = V("fontBody"), [ThemeCatalog.KeyButtonRadius] = V("btnRadius"),
                [ThemeCatalog.KeyCardRadius] = V("cardRadius"), [ThemeCatalog.KeyMode] = V("mode"),
            };
            if (s.GetProperty("themeId").GetString() is { } themeId) settings[ThemeCatalog.KeyThemeId] = themeId;
            if (s.GetProperty("paletteId").GetString() is { } paletteId) settings[ThemeCatalog.KeyPaletteId] = paletteId;

            var resolved = ThemeSettings.Resolve(settings);
            Assert.Empty(resolved.InvalidKeys);
            Assert.Equal(s.GetProperty("css").GetString(), ThemeMarkup.Variables(resolved).ToString());
            Assert.Equal(s.GetProperty("fontsUrl").GetString(), resolved.GoogleFontsUrl);

            // Panelin JS'e verdiği koyu palet ve vurgu (Index.cshtml themePanelJson) sunucunun kullandığıyla aynı olmalı.
            Assert.Equal(s.GetProperty("defaultAccent").GetString(), resolved.DefaultAccent);
            var dark = s.GetProperty("dark");
            Assert.Equal(
                (resolved.Dark.Bg, resolved.Dark.Surface, resolved.Dark.Text, resolved.Dark.Muted, resolved.Dark.Border, resolved.Dark.Field, resolved.Dark.Deep, resolved.Dark.AccentOnDark),
                (dark.GetProperty("bg").GetString(), dark.GetProperty("surface").GetString(), dark.GetProperty("text").GetString(),
                    dark.GetProperty("muted").GetString(), dark.GetProperty("border").GetString(), dark.GetProperty("field").GetString(),
                    dark.GetProperty("deep").GetString(), dark.GetProperty("accentOnDark").GetString()));
            var expectedPalette = resolved.Palette?.Dark ?? resolved.Theme.Dark;
            Assert.Equal(expectedPalette, resolved.Dark);
            if (resolved.Dark.AccentOnDark != null) withAccentOnDark++;
            count++;
            Assert.False(string.IsNullOrWhiteSpace(name));
        }
        Assert.True(count >= 6, $"örnek sayısı {count}");
        Assert.True(withAccentOnDark >= 2, "accentOnDark'lı örnek (vurgu aynı / değişti) eksik");

        // Panel JSON'u koyu paletin bütün alanlarını ve temanın vurgusunu verir.
        var panel = File.ReadAllText(Path.Combine(Repo, "IVA.HotelManagement.Web", "Views", "Admin", "SiteSettings", "Index.cshtml"));
        Assert.Contains("deep = d.Deep, accentOnDark = d.AccentOnDark", panel);
        Assert.Contains("themeAccent = resolvedTheme.Theme.Light.Accent", panel);
        var js = File.ReadAllText(Path.Combine(Repo, "IVA.HotelManagement.Web", "wwwroot", "js", "theme-preview.js"));
        Assert.Contains("root.IvaThemePreview = api", js);
        Assert.Contains("module.exports", js);
    }
}
