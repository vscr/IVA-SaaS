using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Oda Çevirileri (16.11.2026 tasarım): oda başına dil rozetleri ("EN 2/3"), Arapça alanlar sağdan sola,
// tek oda/dil kaydı diğer dili bozmaz, yetkisiz rol sayfayı da kaydı da alamaz. Kayıt ucu ve depolama değişmedi.
public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RoomTranslationPageShowsPerLanguageProgressRtlInputsAndSavesOneRoomLanguage()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "room-translate");
        int second;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            foreach (var (code, rtl) in new[] { ("en", false), ("ar", true) })
            {
                var lang = await db.Languages.FirstOrDefaultAsync(l => l.Code == code);
                if (lang == null) db.Languages.Add(new() { Code = code, Name = code.ToUpperInvariant(), IsRtl = rtl, IsActive = true, DisplayOrder = rtl ? 3 : 2 });
                else { lang.IsRtl = rtl; lang.IsActive = true; }
            }
            await db.SaveChangesAsync();
            // Kaynak: ad + açıklama + yatak dolu, manzara boş → dil başına 3 alan sayılır.
            var room = await db.Rooms.SingleAsync(r => r.Id == a.Room);
            room.Description = "Deniz kenarı bungalov"; room.BedLayout = "Çift kişilik yatak"; room.ViewDescription = null;
            var other = new Room { Name = "İkinci oda", RoomCode = "102", IsActive = true, Capacity = 2, BaseGuestCount = 2, BasePrice = 900 };
            db.Rooms.Add(other);
            await db.SaveChangesAsync();
            second = other.Id;
            var en = await db.Languages.SingleAsync(l => l.Code == "en");
            db.RoomTranslations.Add(new RoomTranslation { RoomId = a.Room, LanguageId = en.Id, Name = "Seaside", Description = "Bungalow by the sea" });
            await db.SaveChangesAsync();
        }

        using var client = host.Client(a.Host);
        await IsolatedSaasHost.LoginAsync(client, a.Email);
        var html = await IsolatedSaasHost.PageAsync(client, "/Admin/RoomTranslation");
        Assert.Equal("2/3", Chip(html, a.Room, "en"));
        Assert.Equal("0/3", Chip(html, a.Room, "ar"));
        Assert.Equal("0/1", Chip(html, second, "en")); // yalnız ad: açıklama/yatak/manzara Türkçesi boş
        Assert.Contains("data-save", html);
        Assert.Contains("Deniz kenarı bungalov", WebUtility.HtmlDecode(html)); // kaynak metin yanında
        var arInputs = Regex.Matches(html, "<(?:input|textarea)[^>]*data-lang=\"ar\"[^>]*>");
        Assert.Equal(8, arInputs.Count); // 2 oda × 4 alan
        Assert.All(arInputs, m => Assert.Contains("dir=\"rtl\"", m.Value));
        Assert.All(Regex.Matches(html, "<(?:input|textarea)[^>]*data-lang=\"en\"[^>]*>"), m => Assert.Contains("dir=\"ltr\"", m.Value));
        Assert.DoesNotContain(" readonly", string.Concat(arInputs.Select(m => m.Value)));

        var token = IsolatedSaasHost.Input(html, "__RequestVerificationToken");
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/Admin/RoomTranslation/Save")
        { Content = JsonContent.Create(new { RoomId = a.Room, LangCode = "ar", Name = "بنغل", Description = "بجانب البحر", BedLayout = "سرير مزدوج", ViewDescription = "" }) })
        {
            request.Headers.Add("RequestVerificationToken", token);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.True(json.RootElement.GetProperty("success").GetBoolean());
        }
        var after = await IsolatedSaasHost.PageAsync(client, "/Admin/RoomTranslation");
        Assert.Equal("3/3", Chip(after, a.Room, "ar"));
        Assert.Equal("2/3", Chip(after, a.Room, "en"));
        Assert.Equal("0/1", Chip(after, second, "ar"));
        Assert.Contains("rt-chip is-full\" data-chip-room=\"" + a.Room + "\" data-chip-lang=\"ar\"", after);
        await using (var verify = host.Services.CreateAsyncScope())
        {
            await verify.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var rows = await verify.ServiceProvider.GetRequiredService<ApplicationDbContext>().RoomTranslations
                .Include(t => t.Language).OrderBy(t => t.Language.Code).ToListAsync();
            Assert.Equal(new[] { "ar", "en" }, rows.Select(r => r.Language.Code));
            Assert.Equal("بجانب البحر", rows[0].Description);
            Assert.Equal("Seaside", rows[1].Name); // EN kaydı dokunulmadı
            Assert.All(rows, r => Assert.Equal(a.Room, r.RoomId));
        }

        // Yetki aynı: Staff ne sayfayı ne kaydı alır.
        await MembershipAndLoginAsync(host, a, client, TenantRole.Staff);
        using (var denied = await client.GetAsync("/Admin/RoomTranslation"))
        { Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode); Assert.Contains("AccessDenied", denied.Headers.Location!.OriginalString); }
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/Admin/RoomTranslation/Save")
        { Content = JsonContent.Create(new { RoomId = a.Room, LangCode = "ar", Name = "x" }) })
        {
            request.Headers.Add("RequestVerificationToken", token);
            using var response = await client.SendAsync(request);
            Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        }
        await using (var verify = host.Services.CreateAsyncScope())
        {
            await verify.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            Assert.Equal("بنغل", (await verify.ServiceProvider.GetRequiredService<ApplicationDbContext>().RoomTranslations
                .Include(t => t.Language).SingleAsync(t => t.Language.Code == "ar")).Name);
        }
    }

    private static string Chip(string html, int room, string lang) =>
        Regex.Match(html, "data-chip-room=\"" + room + "\" data-chip-lang=\"" + lang + "\">[A-Z]+ <b>([0-9]+/[0-9]+)</b>").Groups[1].Value;
}
