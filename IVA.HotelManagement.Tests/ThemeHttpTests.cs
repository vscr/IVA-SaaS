using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

/// <summary>
/// Tema R1 — HTTP (docs/THEME_REDESIGN.md §11 test 3, 8 ve başlık denetimleri): panel kaydı beyaz listesi, kurulum
/// sihirbazının tema adımı, misafir sayfalarının tek tema başlığı ve koyu mod.
/// </summary>
public sealed class ThemeHttpTests
{
    private sealed record Hotel(Guid Id, string Host, string Email);

    private static async Task<Hotel> SeedAsync(IsolatedSaasHost host, string slug, bool setupCompleted)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var email = slug + "@example.test";
        var result = await sp.GetRequiredService<TenantOnboardingService>().CreateAsync(slug, "Synthetic " + slug, email, IsolatedSaasHost.Password, "Synthetic Owner");
        var catalog = sp.GetRequiredService<TenantCatalogService>();
        var domain = await catalog.AddDomainAsync(result.Tenant.Id, slug + ".localhost");
        await catalog.VerifyDomainAsync(result.Tenant.Id, domain.Id);
        await catalog.SetActiveAsync(result.Tenant.Id, true);
        await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(result.Tenant.Id);
        if (setupCompleted) await sp.GetRequiredService<ISiteSettingService>().SetValueAsync(SitePublication.SetupCompletedKey, "true");
        return new Hotel(result.Tenant.Id, slug + ".localhost", email);
    }

    private static async Task SetAsync(IsolatedSaasHost host, Hotel hotel, IEnumerable<KeyValuePair<string, string?>> values)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        var settings = scope.ServiceProvider.GetRequiredService<ISiteSettingService>();
        foreach (var (key, value) in values) await settings.SetValueAsync(key, value);
    }

    private static async Task<Dictionary<string, string?>> ThemeRowsAsync(IsolatedSaasHost host, Hotel hotel)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().SiteSettings
            .Where(s => s.Key.StartsWith("theme_") || s.Key == ThemeCatalog.KeyHomeSections || s.Key == ThemeCatalog.KeyHomeIntroPageId)
            .ToDictionaryAsync(s => s.Key, s => (string?)s.Value);
    }

    private static Dictionary<string, string> ThemeForm(ThemePalette c) => new()
    {
        ["colorPrimary"] = c.Primary, ["colorAccent"] = c.Accent, ["colorBg"] = c.Bg, ["colorSurface"] = c.Surface,
        ["colorText"] = c.Text, ["colorMuted"] = c.Muted, ["colorBorder"] = c.Border,
        ["fontHeading"] = "Raleway", ["fontBody"] = "Nunito", ["btnRadius"] = "9", ["cardRadius"] = "12", ["themeMode"] = "light",
        ["returnTab"] = "tema",
    };

    /// <summary>Panelde seçili takım kartı (aria-pressed="true").</summary>
    private static string SelectedCard(string id) => "class=\"palette-card\" data-palette=\"" + id + "\"\\s+aria-pressed=\"true\"";

    private static async Task<string> PostThemeAsync(HttpClient client, Dictionary<string, string> form)
    {
        using var response = await IsolatedSaasHost.PostAsync(client, "/Admin/Theme", "/Admin/Theme/UpdateTheme", form);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(client, "/Admin/Theme"));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PanelSaveAcceptsOnlyTheWhitelistAndWritesNothingOnError()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "theme-panel", setupCompleted: true);
        var other = await SeedAsync(host, "theme-other", setupCompleted: true);
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        var before = await ThemeRowsAsync(host, hotel);
        var otherBefore = await ThemeRowsAsync(host, other);
        var coffee = ThemeCatalog.FindLegacy("coffee")!.Colors;

        var invalid = new (string Field, string Value)[]
        {
            ("colorPrimary", "red"), ("colorAccent", "#12345"), ("colorText", "#2C2411;}</style>"), ("fontHeading", "Comic Sans"),
            ("fontBody", "Papyrus"), ("btnRadius", "51"), ("cardRadius", "4em"), ("themeMode", "auto"), ("themeId", "heritage2"),
            ("layoutHeader", "giant"), ("layoutHero", "video"), ("homeSections", "[{\"id\":\"video\",\"on\":true}]"),
            ("homeIntroPageId", "999999"), ("paletteId", "lavender"), ("paletteId", "SAGE"),
        };
        foreach (var (field, value) in invalid)
        {
            var form = ThemeForm(coffee);
            form[field] = value;
            var page = await PostThemeAsync(owner, form);
            Assert.Contains("Tema ayarları kaydedilmedi.", page);
            Assert.Equal(before, await ThemeRowsAsync(host, hotel));
        }
        // Hatalı kayıtta otelin girdiği değerler formda kalır.
        var draft = ThemeForm(coffee);
        draft["btnRadius"] = "77";
        draft["colorPrimary"] = "#4A3729";
        var draftPage = await PostThemeAsync(owner, draft);
        Assert.Contains("value=\"#4A3729\"", draftPage);

        // Geçerli kayıt: bütün değerler normalize yazılır, theme_preset yazılmaz.
        var valid = ThemeForm(coffee with { Primary = "#4a3728" });
        valid["themeId"] = "heritage";
        valid["layoutHero"] = "slider";
        var saved = await PostThemeAsync(owner, valid);
        Assert.Contains("Tema ayarları güncellendi.", saved);
        Assert.DoesNotContain("Okunabilirlik uyarısı:", saved);
        // Panelde "Tema: … · özelleştirilmiş" satırı yok (kullanıcı isteği).
        Assert.DoesNotContain("özelleştirilmiş", saved);
        Assert.DoesNotContain("id=\"themeCurrent\"", saved);
        // Renk takımları (THEME_PALETTES §6): 23 kart, eski 13 kart yok; takımı olmayan otelde hiçbir kart seçili değil.
        Assert.Equal(ThemeCatalog.Palettes.Count, Regex.Matches(saved, "class=\"palette-card\" data-palette=").Count);
        foreach (var p in ThemeCatalog.Palettes) Assert.Contains(p.Name, saved);
        Assert.DoesNotContain("Warm Butik", saved);
        Assert.DoesNotContain("data-preset", saved);
        Assert.DoesNotMatch(SelectedCard("[a-z]+"), saved);
        var rows = await ThemeRowsAsync(host, hotel);
        Assert.Equal("#4A3728", rows[ThemeCatalog.KeyPrimary]);
        Assert.Equal("#D4956A", rows[ThemeCatalog.KeyAccent]);
        Assert.Equal("Raleway", rows[ThemeCatalog.KeyFontHeading]);
        Assert.Equal("9px", rows[ThemeCatalog.KeyButtonRadius]);
        Assert.Equal("12px", rows[ThemeCatalog.KeyCardRadius]);
        Assert.Equal("heritage", rows[ThemeCatalog.KeyThemeId]);
        Assert.Equal("slider", rows[ThemeCatalog.KeyLayoutHero]);
        Assert.Equal(before.GetValueOrDefault(ThemeCatalog.KeyLegacyPreset), rows.GetValueOrDefault(ThemeCatalog.KeyLegacyPreset));

        // Düşük kontrast kaydı engellemez; uyarı ve önerilen değer gösterilir.
        var sand = ThemeCatalog.FindLegacy("sand")!.Colors;
        var warned = await PostThemeAsync(owner, ThemeForm(sand));
        Assert.Contains("Tema ayarları güncellendi. Okunabilirlik uyarısı:", warned);
        Assert.Contains("Soluk metin / sayfa zemini: 4,00:1 (en az 4,5)", warned);
        Assert.Contains("id=\"themeContrastWarnings\"", warned);
        Assert.Equal("#8A7A55", (await ThemeRowsAsync(host, hotel))[ThemeCatalog.KeyMuted]);
        Assert.False((await ThemeRowsAsync(host, hotel)).ContainsKey(ThemeCatalog.KeyPaletteId));

        // Takım seçimi: kimlik, 7 renk ve takımın modu yazılır; kart seçili döner.
        var petrol = ThemeCatalog.FindPalette("petrol")!;
        var chosen = ThemeForm(petrol.Light);
        chosen["paletteId"] = "petrol";
        chosen["themeMode"] = "dark";
        var picked = await PostThemeAsync(owner, chosen);
        Assert.Contains("Tema ayarları güncellendi.", picked);
        Assert.DoesNotContain("Okunabilirlik uyarısı:", picked);
        Assert.Matches(SelectedCard("petrol"), picked);
        Assert.Single(Regex.Matches(picked, SelectedCard("[a-z]+")));
        Assert.Contains("Petrol ve Nane: " + petrol.Character, picked);
        rows = await ThemeRowsAsync(host, hotel);
        Assert.Equal(("petrol", "dark", petrol.Light.Bg), (rows[ThemeCatalog.KeyPaletteId], rows[ThemeCatalog.KeyMode], rows[ThemeCatalog.KeyBg]));

        // Takım seçiliyken rengi elle değiştirmek takımı bırakmaz (boş gelen takım kayıtlı değeri silmez).
        var edited = await PostThemeAsync(owner, ThemeForm(petrol.Light with { Accent = "#7FD1B9" }));
        Assert.Matches(SelectedCard("petrol"), edited);
        rows = await ThemeRowsAsync(host, hotel);
        Assert.Equal(("petrol", "#7FD1B9"), (rows[ThemeCatalog.KeyPaletteId], rows[ThemeCatalog.KeyAccent]));

        // Başka otelin kayıtları değişmez.
        Assert.Equal(otherBefore, await ThemeRowsAsync(host, other));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task GuestPagesShareOneThemeHeadAndDarkModeComesFromTheTheme()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "theme-guest", setupCompleted: true);
        var coffee = ThemeCatalog.FindLegacy("coffee")!.Colors;
        await SetAsync(host, hotel, new Dictionary<string, string?>
        {
            [ThemeCatalog.KeyPrimary] = coffee.Primary, [ThemeCatalog.KeyAccent] = coffee.Accent, [ThemeCatalog.KeyBg] = coffee.Bg,
            [ThemeCatalog.KeySurface] = coffee.Surface, [ThemeCatalog.KeyText] = coffee.Text, [ThemeCatalog.KeyMuted] = coffee.Muted,
            [ThemeCatalog.KeyBorder] = coffee.Border, [ThemeCatalog.KeyFontHeading] = "Raleway", [ThemeCatalog.KeyFontBody] = "Nunito",
            [ThemeCatalog.KeyButtonRadius] = "9px", [ThemeCatalog.KeyCardRadius] = "12px", [ThemeCatalog.KeyMode] = "light",
            [ThemeCatalog.KeyLegacyPreset] = "coffee",
        });
        using var guest = host.Client(hotel.Host);

        foreach (var path in new[] { "/", "/bu-sayfa-yok-" + Guid.NewGuid().ToString("N")[..6] })
        {
            using var response = await guest.GetAsync(path);
            var html = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotFound, path + " " + response.StatusCode);
            Assert.Contains("data-mode=\"light\" data-theme=\"heritage\" data-header=\"classic\" data-hero=\"slider\"", html);
            Assert.Single(Regex.Matches(html, "<style id=\"iva-theme\">"));
            Assert.Contains("--iva-accent: #D4956A;", html);
            Assert.Contains("--iva-accent-ink: #141414;", html);
            Assert.Contains("--iva-btn-radius: 9px;", html);
            Assert.Contains("family=Raleway", html);
            Assert.Contains(":root[data-mode=\"dark\"]", html);
            Assert.DoesNotContain("theme-dark.css", html);
            // Yüzen düğmeler yalnız ana sayfada (arama formu) ilk karede gizli başlar; JS kapalıysa <noscript> gösterir.
            if (path == "/")
            {
                Assert.Contains("class=\"sticky-contact-buttons is-over-hero\"", html);
                Assert.Contains("<noscript><style>.sticky-contact-buttons.is-over-hero", html);
            }
            else
                Assert.DoesNotContain("sticky-contact-buttons is-over-hero", html);
        }

        await SetAsync(host, hotel, new Dictionary<string, string?> { [ThemeCatalog.KeyMode] = "dark" });
        var dark = await IsolatedSaasHost.PageAsync(guest, "/");
        Assert.Contains("data-mode=\"dark\"", dark);
        Assert.Contains("theme-dark.css", dark);
        Assert.Contains("--iva-dark-deep: #0D0905;", dark);

        // Renk takımı seçilince koyu palet takımdan gelir (açık renkler otelin kayıtlı değerleri).
        var wine = ThemeCatalog.FindPalette("wine")!;
        await SetAsync(host, hotel, new Dictionary<string, string?> { [ThemeCatalog.KeyPaletteId] = "wine" });
        var winePage = await IsolatedSaasHost.PageAsync(guest, "/");
        Assert.Contains($"--iva-bg: {wine.Dark.Bg};", winePage);
        Assert.Contains($"--iva-dark-deep: {wine.Dark.Deep};", winePage);
        Assert.Contains($"--iva-dark-field: {wine.Dark.Field};", winePage);
        Assert.DoesNotContain("--iva-dark-deep: #0D0905;", winePage);
        Assert.Contains("--iva-accent: #D4956A;", winePage);

        // "Yakında" sayfası her zaman koyu ve aynı başlığı kullanır.
        var soon = await SeedAsync(host, "theme-soon", setupCompleted: false);
        using var soonClient = host.Client(soon.Host);
        using var soonResponse = await soonClient.GetAsync("/Hazirlaniyor");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, soonResponse.StatusCode);
        var soonHtml = await soonResponse.Content.ReadAsStringAsync();
        Assert.Contains("data-mode=\"dark\" data-theme=\"heritage\"", soonHtml);
        Assert.Single(Regex.Matches(soonHtml, "<style id=\"iva-theme\">"));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task SetupWizardThemeStepWritesTheWholeThemeWithTheHotelsColors()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "theme-wizard", setupCompleted: false);
        using var client = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(client, hotel.Email);

        using var finish = await SetupWizardDriver.CompleteAsync(client, new SetupWizardDriver.Options
        {
            BusinessName = "Synthetic Wizard Otel", ContactEmail = hotel.Email, CodePrefix = "W", FinishMode = "panel",
            Images = async c =>
            {
                var page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(c, "/Setup/Step/7"));
                Assert.Equal(ThemeCatalog.Themes.Count, Regex.Matches(page, "name=\"ThemeId\"").Count);
                Assert.Equal(ThemeCatalog.Palettes.Count, Regex.Matches(page, "name=\"ThemePaletteId\"").Count);
                foreach (var p in ThemeCatalog.Palettes) Assert.Contains(p.Name, page);
                Assert.Contains("role=\"radiogroup\"", page);
                foreach (var t in ThemeCatalog.Themes) Assert.Contains(t.Name, page);

                using (var bad = await IsolatedSaasHost.PostAsync(c, "/Setup/Step/7", "/Setup/Step/7", new()
                       { ["ThemeId"] = "heritage2", ["ThemeColorPrimary"] = "#0F4C5C", ["ThemeColorAccent"] = "#E07A5F", ["nav"] = "next" }))
                {
                    Assert.Equal(HttpStatusCode.OK, bad.StatusCode);
                    Assert.Contains("Listedeki temalardan birini seçin.", WebUtility.HtmlDecode(await bad.Content.ReadAsStringAsync()));
                }
                Assert.NotEqual("heritage2", (await ThemeRowsAsync(host, hotel)).GetValueOrDefault(ThemeCatalog.KeyThemeId));

                using (var bad = await IsolatedSaasHost.PostAsync(c, "/Setup/Step/7", "/Setup/Step/7", new()
                       { ["ThemeId"] = "resort", ["ThemePaletteId"] = "lavender", ["ThemeColorPrimary"] = "#0F4C5C", ["ThemeColorAccent"] = "#E07A5F", ["nav"] = "next" }))
                {
                    Assert.Equal(HttpStatusCode.OK, bad.StatusCode);
                    Assert.Contains("Listedeki renk takımlarından birini seçin.", WebUtility.HtmlDecode(await bad.Content.ReadAsStringAsync()));
                }
                Assert.False((await ThemeRowsAsync(host, hotel)).ContainsKey(ThemeCatalog.KeyPaletteId));

                // Takım gönderilmezse temanın takımı (aynı kimlik): bütün değerler temadan, ana ve vurgu otelin.
                await SetupWizardDriver.StepAsync(c, 7, new()
                    { ["ThemeId"] = "resort", ["ThemeColorPrimary"] = "#0f4c5c", ["ThemeColorAccent"] = "#D9822B" });
                var rows = await ThemeRowsAsync(host, hotel);
                var resort = ThemeCatalog.Find("resort")!;
                foreach (var (key, value) in ThemeSettings.ValuesOf(resort))
                {
                    var expected = key switch { ThemeCatalog.KeyPrimary => "#0F4C5C", ThemeCatalog.KeyAccent => "#D9822B", _ => value };
                    Assert.Equal(expected, rows.GetValueOrDefault(key));
                }
                Assert.Equal("resort", rows[ThemeCatalog.KeyPaletteId]);
                Assert.Equal("50px", rows[ThemeCatalog.KeyButtonRadius]);
                Assert.Equal("centered", rows[ThemeCatalog.KeyLayoutHeader]);

                // Adıma dönülünce seçili takım işaretli gelir; başka takım seçilir.
                var back = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(c, "/Setup/Step/7"));
                Assert.Matches("id=\"setup-palette-resort\" value=\"resort\"\\s+checked=\"checked\"", back);
                await SetupWizardDriver.StepAsync(c, 7, new()
                    { ["ThemeId"] = "resort", ["ThemePaletteId"] = "wine", ["ThemeColorPrimary"] = "#5E1F2D", ["ThemeColorAccent"] = "#E4A9B4" });
            }
        });
        Assert.Equal(HttpStatusCode.Redirect, finish.StatusCode);

        // Tema yerleşimi, font ve köşeleri; takımın renkleri, kimliği ve modu (koyu takım koyu açılır); ana ve vurgu otelin.
        var final = await ThemeRowsAsync(host, hotel);
        var wine = ThemeCatalog.FindPalette("wine")!;
        Assert.Equal(("resort", "wine", "dark"), (final[ThemeCatalog.KeyThemeId], final[ThemeCatalog.KeyPaletteId], final[ThemeCatalog.KeyMode]));
        Assert.Equal((wine.Light.Bg, wine.Light.Surface, wine.Light.Text, wine.Light.Muted, wine.Light.Border),
            (final[ThemeCatalog.KeyBg], final[ThemeCatalog.KeySurface], final[ThemeCatalog.KeyText], final[ThemeCatalog.KeyMuted], final[ThemeCatalog.KeyBorder]));
        Assert.Equal(("#5E1F2D", "#E4A9B4"), (final[ThemeCatalog.KeyPrimary], final[ThemeCatalog.KeyAccent]));
        Assert.Equal(("Raleway", "50px", "centered"), (final[ThemeCatalog.KeyFontHeading], final[ThemeCatalog.KeyButtonRadius], final[ThemeCatalog.KeyLayoutHeader]));
    }

    /// <summary>Kart durumu (data-state) ve rozet metni (15.11.2026, "Şu an kullanılan" düzeni).</summary>
    private static string CardWithState(string id, string pressed, string state) =>
        "class=\"palette-card\" data-palette=\"" + id + "\"\\s+aria-pressed=\"" + pressed + "\"\\s+aria-label=\"[^\"]*\"\\s+"
        + "aria-describedby=\"palette-badge-" + id + "\" data-state=\"" + state + "\"";

    private static string Badge(string id, string text) => "<span id=\"palette-badge-" + id + "\">" + text + "</span>";

    private static string InUseCard(string page)
    {
        var start = page.IndexOf("id=\"themeInUse\"", StringComparison.Ordinal);
        Assert.True(start > 0, "Şu an kullanılan kartı yok");
        return page[start..page.IndexOf("</section>", start, StringComparison.Ordinal)];
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PanelShowsWhatIsInUseOnLoadAndMarksAnUnsavedChoiceSeparately()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "theme-inuse", setupCompleted: true);
        var legacy = await SeedAsync(host, "theme-legacy", setupCompleted: true);
        var petrol = ThemeCatalog.FindPalette("petrol")!;
        var other = ThemeCatalog.Palettes.First(p => p.Id != petrol.Id && p.Group != petrol.Group);

        // Takımı kayıtlı otel: özet kartı takım, tema, yazı tipleri ve modu; takımın kartı seçili ve "Kullanılıyor".
        var values = ThemeSettings.ValuesOf(petrol).Select(kv => new KeyValuePair<string, string?>(kv.Key, kv.Value)).ToList();
        values.Add(new(ThemeCatalog.KeyFontHeading, "Raleway"));
        values.Add(new(ThemeCatalog.KeyFontBody, "Nunito"));
        await SetAsync(host, hotel, values);
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        var page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/Theme"));
        var summary = InUseCard(page);
        Assert.Contains("Şu an kullanılan", summary);
        Assert.Contains(">Petrol ve Nane</p>", summary);
        Assert.Contains("<strong id=\"themeInUseTheme\">" + ThemeCatalog.Default.Name + "</strong>", summary);
        Assert.Contains("<strong id=\"themeInUseFonts\">Raleway / Nunito</strong>", summary);
        Assert.Contains("<strong id=\"themeInUseMode\">" + (petrol.IsDark ? "Koyu" : "Açık") + "</strong>", summary);
        // Şerit sitedeki ilk görünümün renkleri: koyu takımda zemin, yüzey ve metin koyu paletten.
        Assert.Contains("background:" + petrol.Light.Primary + ";", summary);
        Assert.Contains("background:" + (petrol.IsDark ? petrol.Dark.Bg : petrol.Light.Bg) + ";", summary);
        Assert.Contains("data-theme-show-card=\"petrol\"", summary);
        Assert.Contains("\"paletteId\":\"petrol\"", summary);
        Assert.Matches(SelectedCard("petrol"), page);
        Assert.Matches(CardWithState("petrol", "true", "in-use"), page);
        Assert.Contains(Badge("petrol", "Kullanılıyor"), page);
        Assert.Single(Regex.Matches(page, "data-state=\"in-use\""));
        Assert.DoesNotMatch("data-state=\"(pending|previous)\"", page);
        // Seçili takımın grubu gizlenmez: ilk açılışta süzgeç "Tümü".
        Assert.Contains("data-palette-filter=\"all\" aria-pressed=\"true\">Tümü</button>", page);
        Assert.DoesNotContain("özelleştirilmiş", page);
        // Kısmi kayıt özet kartını yeniler; kayıt çubuğu ve Vazgeç var.
        Assert.Contains("data-partial-targets=\"#themeInUse\"", page);
        Assert.Contains("id=\"themeSaveBar\"", page);
        Assert.Contains("id=\"themeRevert\" hidden", page);

        // Canlı önizleme: gerçek site iframe'de, masaüstü/telefon düğmeleri, sayfa seçimi, erişilebilir başlık.
        Assert.Contains("id=\"themeLive\" data-site-open=\"true\"", page);
        Assert.Matches("<iframe class=\"theme-live-frame\" id=\"themeLiveFrame\" title=\"[^\"]+\"\\s+sandbox=\"allow-same-origin allow-scripts\"", page);
        Assert.Contains("data-device=\"desktop\" aria-pressed=\"true\"", page);
        Assert.Contains("data-device=\"phone\" aria-pressed=\"false\"", page);
        Assert.Contains("id=\"themeLivePage\"", page);
        Assert.Contains("id=\"themeLiveOpen\"", page);
        Assert.Contains("aria-controls=\"themeLive\"", page);
        Assert.DoesNotContain("id=\"themePreview\"", page);
        Assert.Contains("/js/theme-preview.js", page);
        Assert.Contains("/js/pages/admin-theme-selection.js", page);

        // Büyük önizleme: başlıktaki düğme ve erişilebilir pencere; şeritte takım, yazı tipleri ve mod.
        Assert.Matches("id=\"themeLargeOpen\"\\s+aria-haspopup=\"dialog\" aria-controls=\"themeLarge\"", page);
        Assert.Contains("</i> Büyük önizleme", page);
        Assert.Contains("<dialog class=\"theme-large\" id=\"themeLarge\" role=\"dialog\" aria-modal=\"true\" aria-labelledby=\"themeLargeTitle\">", page);
        Assert.Contains("id=\"themeLargeTitle\"", page);
        Assert.Contains("id=\"themeLargeClose\" aria-label=\"Büyük önizlemeyi kapat\"", page);
        Assert.Contains("id=\"themeLargeSlot\"", page);
        var paletteSelect = page[page.IndexOf("id=\"themeLargePalette\"", StringComparison.Ordinal)..];
        paletteSelect = paletteSelect[..paletteSelect.IndexOf("</select>", StringComparison.Ordinal)];
        Assert.Equal(ThemeCatalog.Palettes.Count, Regex.Matches(paletteSelect, "<option value=\"[a-z]+\">").Count);
        Assert.Contains("id=\"themeLargeFontHeading\"", page);
        Assert.Contains("id=\"themeLargeFontBody\"", page);
        Assert.Contains("data-large-mode=\"light\"", page);
        Assert.Contains("data-large-mode=\"dark\"", page);
        // Pencere formun dışında: içindeki denetimler forma ad taşımaz.
        var dialog = page[page.IndexOf("<dialog class=\"theme-large\"", StringComparison.Ordinal)..page.IndexOf("</dialog>", StringComparison.Ordinal)];
        Assert.DoesNotContain(" name=", dialog);
        Assert.True(page.IndexOf("id=\"themeForm\"", StringComparison.Ordinal) < page.IndexOf("<dialog class=\"theme-large\"", StringComparison.Ordinal));

        // Hatalı kayıt (taslak) başka takımla döner: o kart "Seçildi — kaydedilmedi", kayıtlı kart "Şu an kullanılan",
        // özet kartı kayıtlı takımı göstermeye devam eder.
        var draft = ThemeForm(other.Light);
        draft["paletteId"] = other.Id;
        draft["colorPrimary"] = "red";
        var drafted = await PostThemeAsync(owner, draft);
        Assert.Contains("Tema ayarları kaydedilmedi.", drafted);
        Assert.Matches(CardWithState(other.Id, "true", "pending"), drafted);
        Assert.Contains(Badge(other.Id, "Seçildi — kaydedilmedi"), drafted);
        Assert.Matches(CardWithState("petrol", "false", "previous"), drafted);
        Assert.Contains(Badge("petrol", "Şu an kullanılan"), drafted);
        Assert.Contains(">Petrol ve Nane</p>", InUseCard(drafted));

        // Takım kimliği olmayan eski otel: "Kendi renkleriniz", tema satırı yok (theme_id yok), hiçbir kart seçili değil.
        await SetAsync(host, legacy, [new(ThemeCatalog.KeyThemeId, ""), new(ThemeCatalog.KeyPaletteId, "")]);
        using var legacyOwner = host.Client(legacy.Host);
        await IsolatedSaasHost.LoginAsync(legacyOwner, legacy.Email);
        var legacyPage = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(legacyOwner, "/Admin/Theme"));
        var legacySummary = InUseCard(legacyPage);
        Assert.Contains(">Kendi renkleriniz</p>", legacySummary);
        Assert.DoesNotContain("themeInUseTheme", legacySummary);
        Assert.DoesNotContain("data-theme-show-card", legacySummary);
        Assert.Contains("\"paletteId\":\"\"", legacySummary);
        Assert.DoesNotMatch(SelectedCard("[a-z]+"), legacyPage);
        Assert.DoesNotMatch("data-state=\"(in-use|pending|previous)\"", legacyPage);
        Assert.DoesNotContain(">Kullanılıyor</span>", legacyPage);
        Assert.DoesNotContain("özelleştirilmiş", legacyPage);

        // Yayında olmayan site: iframe yüklenmez, açıklama ve Yayın Durumu bağlantısı gösterilir.
        await SetAsync(host, legacy, [new(SitePublication.PublishedKey, "false")]);
        var closed = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(legacyOwner, "/Admin/Theme"));
        Assert.Contains("id=\"themeLive\" data-site-open=\"false\"", closed);
        Assert.DoesNotContain("id=\"themeLiveFrame\"", closed);
        Assert.DoesNotContain("id=\"themeLargeOpen\"", closed);
        Assert.DoesNotContain("id=\"themeLarge\"", closed);
        Assert.Contains("Siteniz henüz yayında değil", closed);
        Assert.Contains("href=\"/Admin/SitePublish\"", closed);
    }
}
