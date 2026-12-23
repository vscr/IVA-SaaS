using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 14.11.2026 — Fiyat ve Satış Takvimi kısa form ve onay özeti, gerçek HTTP yolu (PostgreSQL): özet kayıtla aynı yetki
// (pricing.edit, Staff reddedilir), antiforgery ve otel ayrımıyla çalışır, eski → yeni değerleri ve sayıları doğru verir,
// hiçbir şey yazmaz; ters tarih bitiş alanına bağlanır; "Onayla" sonrası mevcut kayıt yolu ayrıntılı bildirim bırakır.
// 23.11.2026: form Fiyatlar sayfasında (Sezonlar → "Satışa kapatma ve en az gece"); fiyat kartı sezon formuna geçti, uçlar aynı.
public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task BulkPricePreviewIsReadOnlyTenantScopedAndMatchesTheShortForm()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "bulk-preview-a"); var b = await HotelAsync(host, "bulk-preview-b");
        using var client = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(client, a.Email);
        const string page = "/Admin/Prices";
        const string save = "/Admin/RoomManagement/Pricing";
        const string preview = "/Admin/RoomManagement/PricingPreview";
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.RoomPricings.Add(new RoomPricing { RoomId = a.Room, StartDate = Day, EndDate = Day.AddDays(1), Price = 1500, SeasonName = "Bayram" });
            await db.SaveChangesAsync();
        }

        // Kısa form: kartlar, ilk üç işlem görünür (satışa kapat seçili), diğer kurallar katlı "Diğer"de, tek odalı otelde oda seçili,
        // yerinde kayıt. Fiyat kartı yok (sezon fiyatı Sezonlar formunda).
        var html = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(client, page));
        foreach (var text in new[] { "data-preview-url=\"/Admin/RoomManagement/PricingPreview\"", "data-partial-submit",
                     "action=\"/Admin/RoomManagement/Pricing\"", "data-partial-targets=\"#pricingForm,#stayRules,#dayClosures\"", ">Satışa aç<",
                     ">Satışa kapat<", ">En az gece<", "Diğer: en çok gece, giriş/çıkış, satışı durdur", "id=\"pricingConfirm\"",
                     "Satışa kapatma ve en az gece", "1. Oda", "2. Tarih", "3. İşlem", "Devam et" })
            Assert.Contains(text, html);
        Assert.DoesNotContain(">Fiyat değiştir<", html);
        Assert.Matches("name=\"rows\\[0\\]\\.Action\" value=\"Close\" data-action checked", html);
        Assert.Matches($"name=\"rows\\[0\\]\\.RoomIds\" value=\"{a.Room}\"[^>]*checked", html);
        Assert.DoesNotContain("<table class=\"admin-table\" id=\"bulkRows\"", html);
        var formHtml = html[html.IndexOf("id=\"pricingForm\"", StringComparison.Ordinal)..html.IndexOf("id=\"stayRules\"", StringComparison.Ordinal)];
        Assert.DoesNotContain("OTA", formHtml);
        Assert.DoesNotContain("Channex", formHtml);

        Dictionary<string, string> Form(string action, int days, string? price = "2000") => new()
        {
            ["rows[0].RoomIds[0]"] = a.Room.ToString(), ["rows[0].Action"] = action,
            ["rows[0].StartDate"] = Day.AddDays(-1).ToString("yyyy-MM-dd"), ["rows[0].EndDate"] = Day.AddDays(days - 2).ToString("yyyy-MM-dd"),
            ["rows[0].Price"] = price ?? "", ["replaceSeasons"] = "true"
        };
        async Task<JsonElement> PreviewAsync(Dictionary<string, string> form)
        {
            using var response = await IsolatedSaasHost.PostAsync(client, page, preview, form);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return json.RootElement.Clone();
        }
        var before = await PreviewDigestAsync(host);

        // Fiyat: 4 gece, 2'si sezonlu (1.500), 2'si baz (1.000) → 2.000.
        var price = await PreviewAsync(Form("SetPrice", 4));
        Assert.True(price.GetProperty("success").GetBoolean(), price.GetRawText());
        Assert.Equal("1 oda · 4 gün", price.GetProperty("headline").GetString());
        var line = Assert.Single(price.GetProperty("lines").EnumerateArray());
        Assert.Equal("Fiyat: 1.000–1.500 ₺ → 2.000 ₺", line.GetProperty("summary").GetString());
        Assert.Equal((1000m, 1500m, 4), (line.GetProperty("oldPriceMin").GetDecimal(), line.GetProperty("oldPriceMax").GetDecimal(), line.GetProperty("nights").GetInt32()));
        Assert.Contains("2 gecede kayıtlı sezon fiyatının yerini alacak.", line.GetProperty("notes").EnumerateArray().Select(n => n.GetString()));

        // Üzerine yaz kapalıyken kayıtlı sezon çakışması özetle bildirilir.
        var noReplace = Form("SetPrice", 4); noReplace["replaceSeasons"] = "false";
        var conflict = await PreviewAsync(noReplace);
        Assert.False(conflict.GetProperty("success").GetBoolean());
        Assert.True(conflict.GetProperty("needsReplaceSeasons").GetBoolean());
        Assert.Contains(conflict.GetProperty("errors").EnumerateArray(), e => e.GetString()!.StartsWith("Değişiklik 1: oda 101"));

        // Satışa kapat: geçmiş gün yok (Day ileride); 3 gün kapanacak.
        var close = await PreviewAsync(Form("Close", 3, null));
        Assert.Equal("3 gün satışa kapanacak", Assert.Single(close.GetProperty("lines").EnumerateArray()).GetProperty("summary").GetString());

        // Ters tarih: bitiş alanına bağlanır, kayıtla aynı hata.
        var reversed = Form("Close", 1, null); reversed["rows[0].EndDate"] = Day.AddDays(-3).ToString("yyyy-MM-dd");
        var wrong = await PreviewAsync(reversed);
        Assert.False(wrong.GetProperty("success").GetBoolean());
        var field = Assert.Single(wrong.GetProperty("fieldErrors").EnumerateArray());
        Assert.Equal((0, "EndDate", "Bitiş tarihi başlangıçtan önce olamaz."),
            (field.GetProperty("row").GetInt32(), field.GetProperty("field").GetString(), field.GetProperty("message").GetString()));

        // Başka otelin odası: kaydedilemez, o otelin hiçbir bilgisi dönmez.
        var foreign = Form("SetPrice", 2); foreign["rows[0].RoomIds[0]"] = b.Room.ToString();
        var other = await PreviewAsync(foreign);
        Assert.False(other.GetProperty("success").GetBoolean());
        Assert.Contains("Değişiklik 1: oda seçin.", other.GetProperty("errors").EnumerateArray().Select(e => e.GetString()));
        Assert.DoesNotContain("bulk-preview-b", other.GetRawText());

        // Antiforgery zorunlu.
        using (var noToken = await client.PostAsync(preview, new FormUrlEncodedContent(Form("SetPrice", 2))))
            Assert.NotEqual(HttpStatusCode.OK, noToken.StatusCode);
        Assert.Equal(before, await PreviewDigestAsync(host));

        // Onayla = mevcut kayıt yolu; bildirim oda, tarih ve yeni fiyatı söyler.
        using (var saved = await IsolatedSaasHost.PostAsync(client, page, save, Form("SetPrice", 4)))
        {
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
            Assert.Equal("/Admin/Prices#kisitlar", saved.Headers.Location!.OriginalString);
        }
        var after = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(client, page));
        Assert.Contains($"Synthetic bulk-preview-a · {Day.AddDays(-1).Day}", after);
        Assert.Contains(": gecelik fiyat 2.000 ₺ oldu.", after);
        Assert.NotEqual(before, await PreviewDigestAsync(host));

        // Ön büro (Staff) özet alamaz.
        var held = Form("SetPrice", 2); held["__RequestVerificationToken"] = IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(client, page), "__RequestVerificationToken");
        var final = await PreviewDigestAsync(host);
        await MembershipAndLoginAsync(host, a, client, TenantRole.Staff);
        using (var denied = await client.PostAsync(preview, new FormUrlEncodedContent(held)))
        { Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode); Assert.Contains("AccessDenied", denied.Headers.Location!.OriginalString); }
        Assert.Equal(final, await PreviewDigestAsync(host));
    }

    private static async Task<string> PreviewDigestAsync(IsolatedSaasHost host)
    {
        await using var scope = host.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return JsonSerializer.Serialize(new
        {
            prices = await db.RoomPricings.IgnoreQueryFilters().AsNoTracking().OrderBy(p => p.Id)
                .Select(p => new { p.Id, p.TenantId, p.RoomId, p.StartDate, p.EndDate, p.Price, p.UpdatedAt }).ToListAsync(),
            blocks = await db.BlockedDates.IgnoreQueryFilters().AsNoTracking().OrderBy(p => p.Id)
                .Select(p => new { p.Id, p.TenantId, p.RoomId, p.StartDate, p.EndDate, p.Source }).ToListAsync(),
            rules = await db.StayRestrictions.IgnoreQueryFilters().AsNoTracking().OrderBy(p => p.Id)
                .Select(p => new { p.Id, p.RoomId, p.StartDate, p.EndDate, p.MinNights, p.MaxNights }).ToListAsync(),
            days = await db.StayDayClosures.IgnoreQueryFilters().AsNoTracking().OrderBy(p => p.Id)
                .Select(p => new { p.Id, p.RoomId, p.Date, p.ClosedToArrival, p.ClosedToDeparture, p.StopSell }).ToListAsync()
        });
    }
}
