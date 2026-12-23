using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task UnifiedRoomFormHttpPersistsDecimalsRejectsForeignStaleAndInvalidEdits()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "room-form-a"); var b = await HotelAsync(host, "room-form-b");
        var catalog = await RoomFormCatalog(host, a); var foreign = await RoomFormCatalog(host, b);
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        const string create = "/Admin/RoomManagement/Create";
        var page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, create));
        Assert.Contains("maxlength=\"4000\"", page); Assert.Contains("Synthetic feature room-form-a", page);
        Assert.DoesNotContain("Synthetic feature room-form-b", page);
        var unnamed = RoomHttpForm(0, "", catalog); unnamed["Name"] = "";
        using (var invalidName = await IsolatedSaasHost.PostAsync(owner, create, create, unnamed))
        {
            Assert.Equal(HttpStatusCode.OK, invalidName.StatusCode);
            var invalidHtml = WebUtility.HtmlDecode(await invalidName.Content.ReadAsStringAsync());
            Assert.Contains("Oda adı 1–100 karakter olmalıdır.", invalidHtml);
            Assert.DoesNotContain("The Name field is required", invalidHtml);
        }
        var form = RoomHttpForm(0, "", catalog); form["Description"] = new string('ğ', 4000);
        using (var csrf = await owner.PostAsync(create, new FormUrlEncodedContent(form))) Assert.Equal(HttpStatusCode.BadRequest, csrf.StatusCode);
        using (var saved = await IsolatedSaasHost.PostAsync(owner, create, create, form))
            Assert.True(saved.StatusCode == HttpStatusCode.Redirect, WebUtility.HtmlDecode(await saved.Content.ReadAsStringAsync()));
        int id;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var row = await db.Rooms.SingleAsync(r => r.RoomCode == "202"); id = row.Id;
            Assert.Equal(1000.25m, row.BasePrice); Assert.Equal(0m, row.BreakfastPricePerPersonPerNight); Assert.Equal(12.35m, (await db.RoomExtraServices.SingleAsync()).Price);
            Assert.Equal(4000, row.Description!.Length); Assert.Equal(2, (await db.RoomFeatures.SingleAsync()).Quantity);
        }
        var edit = $"/Admin/RoomManagement/Edit/{id}";
        var editPage = await IsolatedSaasHost.PageAsync(owner, edit);
        Assert.Equal("1000.25", IsolatedSaasHost.Input(editPage, "BasePrice"));
        var version = IsolatedSaasHost.Input(editPage, "Options.Version");
        foreach (var invalid in new[] { "foreign", "bad-capacity", "mixed-decimal", "long-description", "empty-name", "blank-name" })
        {
            var bad = RoomHttpForm(id, version, catalog); bad["Name"] = "Must not save";
            if (invalid == "foreign") bad["Options.Features[0].Id"] = foreign.Feature.ToString();
            if (invalid == "bad-capacity") bad["Capacity"] = "invalid";
            if (invalid == "mixed-decimal") bad["BasePrice"] = "1,000.25";
            if (invalid == "long-description") bad["Description"] = new string('x', 4001);
            if (invalid == "empty-name") bad["Name"] = "";
            if (invalid == "blank-name") bad["Name"] = "   ";
            using var rejected = await IsolatedSaasHost.PostAsync(owner, edit, edit, bad); Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
            var html = WebUtility.HtmlDecode(await rejected.Content.ReadAsStringAsync());
            Assert.Contains("Synthetic feature room-form-a", html); Assert.DoesNotContain("Synthetic feature room-form-b", html);
            Assert.Contains("value=\"12.35\"", html);
            if (invalid.EndsWith("-name"))
            {
                Assert.Contains("Oda adı 1–100 karakter olmalıdır.", html);
                Assert.DoesNotContain("The Name field is required", html);
            }
        }
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); Assert.Equal("Synthetic unified", (await db.Rooms.SingleAsync(r => r.Id == id)).Name);
            var link = await db.RoomFeatures.SingleAsync(); await new RoomFeatureAssignmentService(db).UpdateQuantityAsync(link.Id, 5);
        }
        using (var stale = await IsolatedSaasHost.PostAsync(owner, edit, edit, RoomHttpForm(id, version, catalog)))
        { Assert.Equal(HttpStatusCode.OK, stale.StatusCode); Assert.Contains("Sayfayı yenileyin", WebUtility.HtmlDecode(await stale.Content.ReadAsStringAsync())); }
        using var other = host.Client(b.Host); await IsolatedSaasHost.LoginAsync(other, b.Email);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(edit)).StatusCode);
        version = IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(owner, edit), "Options.Version");
        var update = RoomHttpForm(id, version, catalog); update["Name"] = "Updated unified"; update["Options.Features[0].Quantity"] = "3"; update["Options.Extras[0].Price"] = "55.20";
        using (var saved = await IsolatedSaasHost.PostAsync(owner, edit, edit, update)) Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); Assert.Equal("Updated unified", (await db.Rooms.SingleAsync(r => r.Id == id)).Name);
            Assert.Equal(55.20m, (await db.RoomExtraServices.SingleAsync()).Price); Assert.Equal(3, (await db.RoomFeatures.SingleAsync()).Quantity);
            Assert.Empty(await db.Reservations.ToListAsync()); Assert.Empty(await db.PaymentEntries.ToListAsync());
        }
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await using var gate = new ChannexDatabaseLock(db); await gate.AcquireAsync(CancellationToken.None);
            var feature = await db.RoomFeatures.SingleAsync(); var extra = await db.RoomExtraServices.SingleAsync();
            var token = IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(owner, edit), "__RequestVerificationToken");
            foreach (var (action, body) in new[] {
                ("/Admin/RoomFeatureAssignment/UpdateQuantity", new Dictionary<string,string> { ["roomFeatureId"] = feature.Id.ToString(), ["roomId"] = id.ToString(), ["quantity"] = "9" }),
                ("/Admin/ExtraService/RoomAssignUpdate", new Dictionary<string,string> { ["roomExtraServiceId"] = extra.Id.ToString(), ["roomId"] = id.ToString(), ["price"] = "9" }) })
            {
                body["__RequestVerificationToken"] = token; using var busy = await owner.PostAsync(action, new FormUrlEncodedContent(body));
                // Özellik formu tam sayfa gönderilir: ham JSON yerine sayfaya dönüş + sade bildirim (toast).
                Assert.Equal(action.Contains("RoomFeatureAssignment") ? HttpStatusCode.Redirect : HttpStatusCode.Conflict, busy.StatusCode);
                var shown = busy.StatusCode == HttpStatusCode.Redirect
                    ? await IsolatedSaasHost.PageAsync(owner, busy.Headers.Location!.OriginalString) : await busy.Content.ReadAsStringAsync();
                shown = WebUtility.HtmlDecode(shown);
                Assert.Contains("Rezervasyon kanalıyla eşitleme sürüyor; değişiklik kaydedilmedi.", shown);
                Assert.DoesNotContain("Başka bir Channex işlemi", shown);
            }
            using var reorder = new HttpRequestMessage(HttpMethod.Post, "/Admin/RoomFeatureAssignment/Reorder") { Content = JsonContent.Create(new[] { feature.Id }) };
            reorder.Headers.Add("RequestVerificationToken", token); using var busyReorder = await owner.SendAsync(reorder); Assert.Equal(HttpStatusCode.Conflict, busyReorder.StatusCode);
            // Sürükle-bırak/ok ile sıralama: 409 gövdesi sahibe gösterilecek sade cümleyi taşır (teknik metin yok).
            var reorderError = JsonDocument.Parse(await busyReorder.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString()!;
            Assert.StartsWith("Rezervasyon kanalıyla eşitleme sürüyor; değişiklik kaydedilmedi.", reorderError); Assert.DoesNotContain("Channex", reorderError);
            // Özellik atama sayfası CSP ile uyumlu: içerikte satır içi betik, style ya da on* yok; davranış sayfa betiğinde.
            var manage = await IsolatedSaasHost.PageAsync(owner, $"/Admin/RoomFeatureAssignment/Manage/{id}");
            var manageMain = manage[manage.IndexOf("<main", StringComparison.Ordinal)..manage.IndexOf("</main>", StringComparison.Ordinal)];
            Assert.DoesNotMatch(new System.Text.RegularExpressions.Regex(@"\sstyle\s*=|\son[a-z]+\s*=|<script", System.Text.RegularExpressions.RegexOptions.IgnoreCase), manageMain);
            Assert.Contains("data-auto-submit", manageMain); Assert.Contains("data-move=\"up\"", manageMain); Assert.Contains("data-feature-sort", manageMain);
            Assert.Contains("/js/pages/admin-room-features.js", manage); Assert.Contains("/css/pages/admin-room-features.css", manage);
            var busyForm = RoomHttpForm(id, IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(owner, edit), "Options.Version"), catalog);
            using var busyEdit = await IsolatedSaasHost.PostAsync(owner, edit, edit, busyForm); Assert.Equal(HttpStatusCode.OK, busyEdit.StatusCode);
            Assert.Contains("Rezervasyon kanalıyla eşitleme sürüyor; değişiklik kaydedilmedi.", WebUtility.HtmlDecode(await busyEdit.Content.ReadAsStringAsync()));
            Assert.Equal(55.20m, (await db.RoomExtraServices.AsNoTracking().SingleAsync()).Price);
            Assert.Equal(3, (await db.RoomFeatures.AsNoTracking().SingleAsync()).Quantity);
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task UnifiedRoomFormHttpHonorsModuleMembershipAndLicenseBoundaries()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "room-form-roles"); var catalog = await RoomFormCatalog(host, a);
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        var edit = $"/Admin/RoomManagement/Edit/{a.Room}";
        var version = IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(owner, edit), "Options.Version");
        var first = RoomHttpForm(a.Room, version, catalog);
        using (var saved = await IsolatedSaasHost.PostAsync(owner, edit, edit, first)) Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(a.Id, "Synthetic off", []);
        var closed = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, edit));
        Assert.Contains("name=\"Options.EditExtras\"", closed); // Ek hizmetler her pakette açıktır.
        version = IsolatedSaasHost.Input(closed, "Options.Version");
        var allowed = RoomHttpForm(a.Room, version, catalog); allowed.Remove("Options.EditExtras"); allowed["Name"] = "Core with module off";
        using (var saved = await IsolatedSaasHost.PostAsync(owner, edit, edit, allowed)) Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Staff);
        using (var denied = await owner.GetAsync(edit))
        { Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode); Assert.Contains("/Admin/AccessDenied", denied.Headers.Location!.OriginalString); }
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Administrator); await IsolatedSaasHost.PageAsync(owner, edit);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var platform = await db.Users.SingleAsync(u => u.Email == IsolatedSaasHost.PlatformEmail);
            await scope.ServiceProvider.GetRequiredService<TenantSubscriptionService>().UpdateAsync(a.Id,
                new(DateOnly.FromDateTime(DateTime.Today).AddDays(-30), DateOnly.FromDateTime(DateTime.Today).AddDays(-20), 1000, SubscriptionState.Active, 0, "Synthetic expired"), platform.Id);
        }
        var readonlyPage = await IsolatedSaasHost.PageAsync(owner, edit); allowed["__RequestVerificationToken"] = IsolatedSaasHost.Input(readonlyPage, "__RequestVerificationToken");
        using (var denied = await owner.PostAsync(edit, new FormUrlEncodedContent(allowed))) Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); Assert.Equal("Core with module off", (await db.Rooms.SingleAsync()).Name);
            Assert.Equal(12.35m, (await db.RoomExtraServices.SingleAsync()).Price);
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RoomTranslationHttpAccepts4000CharactersAndRejectsOversizeWithoutOverwrite()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true); var a = await HotelAsync(host, "room-description");
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            if (!await db.Languages.AnyAsync(l => l.Code == "en")) { db.Languages.Add(new() { Code = "en", Name = "English" }); await db.SaveChangesAsync(); }
        }
        using var client = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(client, a.Email);
        var token = IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(client, "/Admin/RoomTranslation"), "__RequestVerificationToken");
        foreach (var size in new[] { 4000, 4001 })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/Admin/RoomTranslation/Save") { Content = JsonContent.Create(new { RoomId = a.Room, LangCode = "en", Name = "Synthetic", Description = new string('ş', size) }) };
            request.Headers.Add("RequestVerificationToken", token); using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()); Assert.Equal(size == 4000, json.RootElement.GetProperty("success").GetBoolean());
        }
        await using var verify = host.Services.CreateAsyncScope(); await verify.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
        Assert.Equal(new string('ş', 4000), (await verify.ServiceProvider.GetRequiredService<ApplicationDbContext>().RoomTranslations.SingleAsync()).Description);
    }

    private static Dictionary<string, string> RoomHttpForm(int id, string version, (int Feature, int Extra) catalog) => new()
    {
        ["Id"] = id.ToString(), ["RoomCode"] = "202", ["Name"] = "Synthetic unified", ["Capacity"] = "4", ["BaseGuestCount"] = "2", ["BasePrice"] = "1000.25",
        ["ExtraGuestPrice"] = "35.75", ["BreakfastPricePerPersonPerNight"] = "30.50", ["IsActive"] = "true", ["Options.Version"] = version, ["Options.EditExtras"] = "true",
        ["Options.Features[0].Id"] = catalog.Feature.ToString(), ["Options.Features[0].Selected"] = "true", ["Options.Features[0].Quantity"] = "2",
        ["Options.Extras[0].Id"] = catalog.Extra.ToString(), ["Options.Extras[0].Selected"] = "true", ["Options.Extras[0].Price"] = "12.35"
    };
    private static async Task<(int Feature, int Extra)> RoomFormCatalog(IsolatedSaasHost host, Hotel hotel)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(hotel.Id, "Synthetic form", [ModuleKeys.ExtraServices]);
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var feature = new Feature { Kind = FeatureKind.Feature, Translations = [new() { LanguageCode = "tr", Name = "Synthetic feature " + hotel.Host.Split('.')[0] }] };
        var extra = new ExtraService { Name = "Synthetic transfer", PricingType = ExtraServicePricingType.FixedPerReservation };
        db.Features.Add(feature); db.ExtraServices.Add(extra); await db.SaveChangesAsync(); return (feature.Id, extra.Id);
    }
}
