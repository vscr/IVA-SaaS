using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

// H7 (29.11.2026): /Reservation/Create (_BookingLayout) money-format.js yüklemiyordu; reservation-wizard.js
// window.MoneyFormat.display çağırınca arama "Bağlantı kesildi", takvim "Takvim yüklenemedi" gösterdi.
// Sözleşme: wwwroot/js altında MoneyFormat kullanan her betik, onu yükleyen her sayfada money-format.js'ten SONRA gelir
// ve money-format.js sayfada bir kez yüklenir. Yalnız sentetik veri.
public sealed class WizardMoneyFormatContractTests
{
    private const string MoneyScript = "~/js/money-format.js";
    private static readonly string WebDir = Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web");
    private static readonly Regex ScriptSrc = new("<script\\b[^>]*\\bsrc=\"([^\"]+)\"", RegexOptions.IgnoreCase);

    // wwwroot/js altında (lib hariç) yorum satırı dışında MoneyFormat geçen betikler: "js/pages/reservation-wizard.js" biçiminde.
    internal static IReadOnlyList<string> MoneyFormatConsumers()
    {
        var root = Path.Combine(WebDir, "wwwroot");
        return Directory.EnumerateFiles(Path.Combine(root, "js"), "*.js", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .Where(rel => !rel.StartsWith("js/lib/", StringComparison.Ordinal) && rel != "js/money-format.js")
            .Where(rel => File.ReadLines(Path.Combine(root, rel)).Any(line =>
            {
                var t = line.TrimStart();
                return !(t.StartsWith("//", StringComparison.Ordinal) || t.StartsWith("*", StringComparison.Ordinal) || t.StartsWith("/*", StringComparison.Ordinal))
                    && Regex.IsMatch(line, "\\bMoneyFormat\\b");
            }))
            .OrderBy(rel => rel, StringComparer.Ordinal)
            .ToArray();
    }

    [Fact]
    public void ConsumerListFindsTheKnownMoneyFormatScripts()
    {
        var consumers = MoneyFormatConsumers();
        foreach (var known in new[] { "js/pages/reservation-wizard.js", "js/pages/room-details.js", "js/pages/admin-calendar.js", "js/site.js" })
            Assert.Contains(known, consumers);
        // Yalnız yorumda geçen ad tüketici sayılmaz (license-dates.js kendi biçimini kullanır).
        Assert.DoesNotContain("js/license-dates.js", consumers);
        Assert.DoesNotContain("js/pages/admin-calendar-sheet.js", consumers);
    }

    [Fact]
    public void EveryViewThatLoadsAMoneyFormatConsumerLoadsMoneyFormatFirstAndOnce()
    {
        var consumers = MoneyFormatConsumers();
        var views = Directory.EnumerateFiles(Path.Combine(WebDir, "Views"), "*.cshtml", SearchOption.AllDirectories).ToArray();
        var defaultLayout = Regex.Match(File.ReadAllText(Path.Combine(WebDir, "Views", "_ViewStart.cshtml")), "Layout\\s*=\\s*\"([^\"]+)\"").Groups[1].Value;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var failures = new List<string>();

        foreach (var view in views)
        {
            var text = File.ReadAllText(view);
            var name = Path.GetRelativePath(WebDir, view).Replace('\\', '/');
            foreach (Match m in ScriptSrc.Matches(text))
            {
                var src = m.Groups[1].Value.Split('?')[0];
                if (!src.StartsWith("~/", StringComparison.Ordinal) || !consumers.Contains(src[2..])) continue;
                seen.Add(src[2..]);
                var own = text.IndexOf(MoneyScript, StringComparison.Ordinal);
                if (own >= 0 && own < m.Index) { CheckSingle(name, text, null); continue; }

                var isLayout = text.Contains("RenderBody()", StringComparison.Ordinal);
                var layoutName = Regex.Match(text, "Layout\\s*=\\s*\"([^\"]+)\"").Groups[1].Value;
                if (isLayout || (layoutName.Length == 0 && Path.GetFileName(view).StartsWith('_')))
                {
                    failures.Add($"{name}: {src} money-format.js'ten önce (ya da onsuz) yükleniyor.");
                    continue;
                }
                if (layoutName.Length == 0) layoutName = defaultLayout;
                var layoutPath = layoutName.StartsWith("~/", StringComparison.Ordinal)
                    ? Path.Combine(WebDir, layoutName[2..].Replace('/', Path.DirectorySeparatorChar))
                    : Path.Combine(WebDir, "Views", "Shared", layoutName + ".cshtml");
                Assert.True(File.Exists(layoutPath), $"{name}: yerleşim bulunamadı ({layoutName}).");
                var layout = File.ReadAllText(layoutPath);
                var section = text.LastIndexOf("@section Scripts", m.Index, StringComparison.Ordinal);
                var anchor = section >= 0
                    ? layout.IndexOf("RenderSectionAsync(\"Scripts\"", StringComparison.Ordinal)
                    : layout.IndexOf("RenderBody()", StringComparison.Ordinal);
                var money = layout.IndexOf(MoneyScript, StringComparison.Ordinal);
                if (anchor < 0 || money < 0 || money > anchor)
                    failures.Add($"{name}: {src} için {layoutName} money-format.js'i sayfa betiklerinden önce yüklemiyor.");
                else CheckSingle(name, text, layout);
            }
        }

        // Yerleşimin kendi yüklediği tüketiciler (ör. _Layout → site.js) yukarıda layout dosyası olarak denetlendi.
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        foreach (var page in new[] { "js/pages/reservation-wizard.js", "js/pages/room-details.js", "js/pages/admin-calendar.js", "js/site.js" })
            Assert.Contains(page, seen);

        void CheckSingle(string name, string view, string? layout)
        {
            var count = Regex.Matches(view + (layout ?? ""), Regex.Escape(MoneyScript)).Count;
            if (count != 1) failures.Add($"{name}: money-format.js {count} kez yükleniyor (bir kez olmalı).");
        }
    }

    [Fact]
    public void BookingLayoutLoadsMoneyFormatBeforeThePageScripts()
    {
        var booking = File.ReadAllText(Path.Combine(WebDir, "Views", "Shared", "_BookingLayout.cshtml"));
        var money = booking.IndexOf("<script src=\"~/js/money-format.js\" asp-append-version=\"true\"></script>", StringComparison.Ordinal);
        Assert.True(money > 0, "_BookingLayout money-format.js'i _Layout ile aynı biçimde yüklemeli.");
        Assert.True(money < booking.IndexOf("RenderSectionAsync(\"Scripts\"", StringComparison.Ordinal));
        var wizard = File.ReadAllText(Path.Combine(WebDir, "Views", "Reservation", "CreateWizard.cshtml"));
        Assert.Contains("Layout = \"_BookingLayout\"", wizard);
        Assert.DoesNotContain("money-format.js", wizard);
    }

    // Gerçek MVC hattı: sayfaların ürettiği HTML'de script sırası. MoneyFormat kullanan her yerel betikten önce
    // money-format.js gelir; sayfada tek kez bulunur.
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RenderedGuestAndPanelPagesLoadMoneyFormatBeforeItsConsumers()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var (hostName, email, roomId) = await SeedAsync(host, "h7-money");
        var consumers = MoneyFormatConsumers().Select(c => "/" + c).ToHashSet(StringComparer.Ordinal);

        using var guest = host.Client(hostName);
        var wizard = await IsolatedSaasHost.PageAsync(guest, "/Reservation/Create");
        var wizardScripts = Scripts(wizard);
        var moneyAt = wizardScripts.IndexOf("/js/money-format.js");
        var wizardAt = wizardScripts.IndexOf("/js/pages/reservation-wizard.js");
        Assert.True(moneyAt >= 0, "Sihirbaz sayfası money-format.js yüklemeli.");
        Assert.True(wizardAt > moneyAt, "money-format.js, reservation-wizard.js'ten önce gelmeli.");
        Assert.Single(wizardScripts, s => s == "/js/money-format.js");

        var pages = new List<(string Path, string Html)> { ("/Reservation/Create", wizard) };
        foreach (var path in new[] { "/en/Reservation/Create", "/ar/Reservation/Create", "/", "/Room", $"/Room/Details/{roomId}" })
            pages.Add((path, await IsolatedSaasHost.PageAsync(guest, path)));
        using var owner = host.Client(hostName);
        await IsolatedSaasHost.LoginAsync(owner, email);
        pages.Add(("/Admin/Calendar", await IsolatedSaasHost.PageAsync(owner, "/Admin/Calendar")));

        var checkedConsumers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, html) in pages)
        {
            var scripts = Scripts(html);
            var money = scripts.IndexOf("/js/money-format.js");
            foreach (var (src, index) in scripts.Select((s, i) => (s, i)).Where(x => consumers.Contains(x.s)))
            {
                Assert.True(money >= 0 && money < index, $"{path}: {src} money-format.js'ten önce ya da onsuz yükleniyor.");
                checkedConsumers.Add(src);
            }
            if (money >= 0) Assert.Single(scripts, s => s == "/js/money-format.js");
        }
        foreach (var expected in new[] { "/js/pages/reservation-wizard.js", "/js/pages/room-details.js", "/js/pages/admin-calendar.js", "/js/site.js" })
            Assert.Contains(expected, checkedConsumers);
    }

    private static List<string> Scripts(string html) =>
        ScriptSrc.Matches(html).Select(m => m.Groups[1].Value.Split('?')[0]).ToList();

    private static async Task<(string Host, string Email, int RoomId)> SeedAsync(IsolatedSaasHost host, string slug)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var result = await sp.GetRequiredService<TenantOnboardingService>().CreateAsync(
            slug, "Synthetic " + slug, slug + "@example.test", IsolatedSaasHost.Password, "Synthetic Owner");
        var catalog = sp.GetRequiredService<TenantCatalogService>();
        var domain = await catalog.AddDomainAsync(result.Tenant.Id, slug + ".localhost");
        await catalog.VerifyDomainAsync(result.Tenant.Id, domain.Id);
        await catalog.SetActiveAsync(result.Tenant.Id, true);
        await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(result.Tenant.Id);
        await sp.GetRequiredService<ISiteSettingService>().SetValueAsync("setup_completed", "true");
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var room = new Room { Name = "Synthetic " + slug, RoomCode = "101", IsActive = true, Capacity = 2, BaseGuestCount = 2, BasePrice = 1000 };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        return (domain.Host, slug + "@example.test", room.Id);
    }
}
