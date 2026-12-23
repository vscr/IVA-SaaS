using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Fiyat seçenekleri (14.11.2026 panel sadeleştirme #6; 23.11.2026 Fiyatlar sayfasının 3. bölümü) gerçek HTTP hattında:
// satır kısa açıklama ve gecelik örnek gösterir; form 3 adımlıdır (yön + yüzde, eksi işareti yok, kayıtta işaretli);
// kayıt sayfa yenilenmeden (kısmi gönderim) yapılır ve seçeneğe özel bildirim verir; reddedilen kayıt aynı formda, girilen
// değerlerle ve alanın altında hatayla döner; "Aktif" anahtarı yalnız etkinliği değiştirir; başka otelin seçeneği bulunamaz;
// antiforgery ve yetki değişmedi. Rezervasyon sitelerinde satış onayı tarayıcıda sorulur (js/admin-rate-plan.test.js).
public sealed partial class TenantHttpIsolationAcceptanceTests
{
    private const string RatePlanPage = "/Admin/Prices";
    private const string RatePlanActions = "/Admin/RatePlan";

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RatePlanPageShowsResultSentencesAndSavesInPlaceWithFieldErrors()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var hotel = await HotelAsync(host, "plan-page");
        var other = await HotelAsync(host, "plan-page-b");
        var id = await SeedPlanAsync(host, hotel, "Erken rezervasyon", 20);
        var foreignId = await SeedPlanAsync(host, other, "Başka otel", -15);
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);

        // Eski adres Fiyatlar'ın seçenekler bölümüne yönlenir.
        using (var moved = await owner.GetAsync(RatePlanActions))
        {
            Assert.Equal(HttpStatusCode.Redirect, moved.StatusCode);
            Assert.Equal("/Admin/Prices#secenekler", moved.Headers.Location!.OriginalString);
        }

        // İlk görünüm: Standart satırı, seçenek satırı (kısa açıklama + gecelik örnek), düzenleme ve ekleme katlı.
        var page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, RatePlanPage));
        Assert.Contains("data-option-standard", page);
        Assert.Contains("<p class=\"option-short\" data-option-short>%20 pahalı · iade edilmez · kahvaltı dahil</p>", page);
        Assert.Contains("<p class=\"option-example\">Synthetic plan-page: 1.000,00 ₺ → 1.200,00 ₺ / gece</p>", page);
        Assert.Matches($"<details class=\"option-edit\" id=\"plan-edit-{id}\"\\s*>", page);
        Assert.Matches("<details class=\"option-new-panel\"\\s*>", page);
        Assert.Contains("Rezervasyon sitelerinde sat", page);
        Assert.Contains("Rezervasyon sitelerine henüz bağlı değilsiniz", page);
        Assert.Contains("data-partial-page=\"prices\"", page);
        Assert.Matches($"<form method=\"post\" action=\"/Admin/RatePlan/Update/{id}\" class=\"option-form\" novalidate data-partial-submit\\s+data-partial-targets=\"#secenekListe\" data-partial-anchor=\"#plan-{id}\"", page);
        Assert.Contains($"action=\"/Admin/RatePlan/SetActive/{id}\"", page);
        Assert.Matches($"id=\"p{id}Pct\" name=\"AdjustmentPercent\" value=\"20\"", page);          // eksi işareti yok
        Assert.Matches($"name=\"priceDirection\" value=\"pricier\" checked=\"checked\"", page);
        Assert.Contains("value=\"BedAndBreakfast\" selected", page);
        Assert.Contains("/js/pages/admin-rate-plan.js", page);
        Assert.Contains("/js/pages/admin-prices.js", page);
        Assert.Contains("/js/partial-submit.js", page);
        Assert.DoesNotContain("Başka otel", page);
        var main = page[page.IndexOf("class=\"prices-page\"", StringComparison.Ordinal)..];
        main = main[..main.IndexOf("</main>", StringComparison.Ordinal)];
        main = Regex.Replace(main, "<[^>]*>", " ");
        Assert.DoesNotMatch(@"\bOTA\b|\bChannex\b|\bARI\b|RatePlan", main);

        // Reddedilen kayıt: aynı form açık, girilenler duruyor, hata alanın altında; kayıt değişmedi.
        using (var rejected = await PartialPostAsync(owner, $"{RatePlanActions}/Update/{id}", PlanForm("", "pricier", "15", sell: false)))
        {
            Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
            var html = WebUtility.HtmlDecode(await rejected.Content.ReadAsStringAsync());
            Assert.Contains("data-partial-page=\"prices\"", html);
            Assert.Matches($"<details class=\"option-edit\" id=\"plan-edit-{id}\" open=\"open\">", html);
            Assert.Contains($"<span class=\"field-error\" id=\"p{id}NameError\">Seçeneğe bir ad verin.</span>", html);
            Assert.Contains($"aria-describedby=\"p{id}NameError\"", html);
            Assert.Equal("15", InputValue(html, $"p{id}Pct"));
            Assert.Equal("Kahvaltı 08-10", InputValue(html, $"p{id}Note"));
            Assert.Contains(("error", "Seçenek kaydedilmedi: Seçeneğe bir ad verin."), ToastNotificationTests.Toasts(html));
        }
        using (var rejected = await PartialPostAsync(owner, $"{RatePlanActions}/Update/{id}", PlanForm("Erken rezervasyon yeni", "pricier", "500", sell: true)))
        {
            var html = WebUtility.HtmlDecode(await rejected.Content.ReadAsStringAsync());
            Assert.Contains($"<span class=\"field-error\" id=\"p{id}PctError\">Fark en fazla %100 olabilir.</span>", html);
            Assert.Equal("Erken rezervasyon yeni", InputValue(html, $"p{id}Name"));
            Assert.Equal("500", InputValue(html, $"p{id}Pct"));
            Assert.Matches($"id=\"p{id}Sell\"\\s+checked=\"checked\"", html);
        }
        using (var rejected = await PartialPostAsync(owner, $"{RatePlanActions}/Update/{id}", PlanForm("Erken rezervasyon", "cheaper", "", sell: false)))
        {
            var html = WebUtility.HtmlDecode(await rejected.Content.ReadAsStringAsync());
            Assert.Contains($"<span class=\"field-error\" id=\"p{id}PctError\">Ne kadar ucuz olacağını yüzde olarak girin (ör. 10).</span>", html);
            Assert.Matches("name=\"priceDirection\" value=\"cheaper\" checked=\"checked\"", html);
            // Önizleme aynı fiyatı göstermez, yüzdeyi ister.
            Assert.Matches($"<p class=\"option-preview is-waiting\" id=\"p{id}Preview\"[^>]*>Fark yüzdesini girin</p>", html);
        }
        await AssertPlanAsync(host, hotel, id, "Erken rezervasyon", 20, sell: false);

        // Başarılı kayıt: "Daha ucuz" + 10 → kayıtta -10; aynı sayfaya, satıra döner; bildirim seçeneği ve sitelerdeki değişikliği söyler.
        using (var saved = await PartialPostAsync(owner, $"{RatePlanActions}/Update/{id}", PlanForm("Erken rezervasyon", "cheaper", "10", sell: true)))
        {
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
            Assert.Equal($"/Admin/Prices#plan-{id}", saved.Headers.Location!.OriginalString);
        }
        await AssertPlanAsync(host, hotel, id, "Erken rezervasyon", -10, sell: true);
        page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, RatePlanPage));
        Assert.Equal([("success", "\"Erken rezervasyon\" seçeneği kaydedildi. Rezervasyon sitelerinde satışa açılacak.")], ToastNotificationTests.Toasts(page));
        Assert.Contains("%10 ucuz · iade edilmez · kahvaltı dahil", page);
        Assert.Contains("Synthetic plan-page: 1.000,00 ₺ → 900,00 ₺ / gece", page);
        Assert.Contains("Sitelerde satışta", page);
        Assert.Contains("data-sell-initial=\"true\"", page);
        Assert.Matches($"id=\"p{id}Pct\" name=\"AdjustmentPercent\" value=\"10\"", page);

        // "Daha pahalı" + 25 → +25; "Aynı" → 0 (iade edilmez olduğu için geçerli).
        using (var saved = await PartialPostAsync(owner, $"{RatePlanActions}/Update/{id}", PlanForm("Erken rezervasyon", "pricier", "25", sell: false)))
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        await AssertPlanAsync(host, hotel, id, "Erken rezervasyon", 25, sell: false);
        page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, RatePlanPage));
        Assert.Equal([("success", "\"Erken rezervasyon\" seçeneği kaydedildi. Rezervasyon sitelerinde satışa kapatılacak.")], ToastNotificationTests.Toasts(page));
        using (var saved = await PartialPostAsync(owner, $"{RatePlanActions}/Update/{id}", PlanForm("Erken rezervasyon", "same", "40", sell: false)))
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        await AssertPlanAsync(host, hotel, id, "Erken rezervasyon", 0, sell: false);

        // Yeni seçenek: reddedilirse ekleme bölümü açık kalır, girilenler durur; eklenince bildirim seçeneğin adını söyler.
        var create = new Dictionary<string, string>
        {
            ["Name"] = "Hafta sonu", ["priceDirection"] = "same", ["AdjustmentPercent"] = "", ["IsActive"] = "true", ["SortOrder"] = "2", ["BoardType"] = ""
        };
        using (var rejected = await PartialPostAsync(owner, $"{RatePlanActions}/Create", new(create)))
        {
            Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
            var html = WebUtility.HtmlDecode(await rejected.Content.ReadAsStringAsync());
            Assert.Matches("<details class=\"option-new-panel\" open=\"open\">", html);
            Assert.Contains("<span class=\"field-error\" id=\"newPctError\">Seçenek Standart'tan farklı olmalı", html);
            Assert.Equal("Hafta sonu", InputValue(html, "newName"));
            Assert.DoesNotMatch("id=\"newNr\"\\s+checked", html);   // girilen (kapalı) iade seçimi korunur
            Assert.Matches("name=\"priceDirection\" value=\"same\" checked=\"checked\"", html);
        }
        create["priceDirection"] = "cheaper"; create["AdjustmentPercent"] = "5";
        using (var added = await PartialPostAsync(owner, $"{RatePlanActions}/Create", new(create)))
        {
            Assert.Equal(HttpStatusCode.Redirect, added.StatusCode);
            Assert.Equal("/Admin/Prices#secenekler", added.Headers.Location!.OriginalString);
        }
        page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, RatePlanPage));
        Assert.Equal([("success", "\"Hafta sonu\" seçeneği eklendi.")], ToastNotificationTests.Toasts(page));
        Assert.Contains("%5 ucuz · iptal koşulu sezona göre", page);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            var added = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().RatePlans.AsNoTracking().SingleAsync(p => p.Name == "Hafta sonu");
            Assert.Equal(-5m, added.AdjustmentPercent);
        }

        // "Aktif" anahtarı: yalnız etkinlik değişir.
        using (var toggled = await PartialPostAsync(owner, $"{RatePlanActions}/SetActive/{id}", new() { ["isActive"] = "false" }))
        {
            Assert.Equal(HttpStatusCode.Redirect, toggled.StatusCode);
            Assert.Equal($"/Admin/Prices#plan-{id}", toggled.Headers.Location!.OriginalString);
        }
        page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, RatePlanPage));
        Assert.Equal([("success", "\"Erken rezervasyon\" misafire sunulmuyor.")], ToastNotificationTests.Toasts(page));
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            var plan = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().RatePlans.AsNoTracking().SingleAsync(p => p.Id == id);
            Assert.False(plan.IsActive);
            Assert.Equal((0m, true, BoardType.BedAndBreakfast), (plan.AdjustmentPercent, plan.NonRefundable, plan.BoardType));
        }

        // Başka otelin seçeneği: güncellenemez, kapatılamaz, silinemez (bulunamadı); o kayıt değişmez.
        foreach (var (action, form) in new (string, Dictionary<string, string>)[]
                 {
                     ($"Update/{foreignId}", PlanForm("Ele geçirildi", "pricier", "50", sell: true)),
                     ($"SetActive/{foreignId}", new() { ["isActive"] = "false" }),
                     ($"Delete/{foreignId}", new())
                 })
        {
            using var response = await PartialPostAsync(owner, $"{RatePlanActions}/{action}", form);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal("/Admin/Prices#secenekler", response.Headers.Location!.OriginalString);
            Assert.Contains(("error", "Seçenek bulunamadı."), ToastNotificationTests.Toasts(WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, RatePlanPage))));
        }
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var foreign = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().RatePlans.IgnoreQueryFilters().AsNoTracking().SingleAsync(p => p.Id == foreignId);
            Assert.Equal(("Başka otel", -15m, true, false), (foreign.Name, foreign.AdjustmentPercent, foreign.IsActive, foreign.SellOnChannels));
        }

        // Antiforgery ve yetki değişmedi.
        using (var csrf = await owner.PostAsync($"{RatePlanActions}/Update/{id}", new FormUrlEncodedContent(PlanForm("CSRF", "pricier", "10", sell: false))))
            Assert.Equal(HttpStatusCode.BadRequest, csrf.StatusCode);
        var token = IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(owner, RatePlanPage), "__RequestVerificationToken");
        await MembershipAndLoginAsync(host, hotel, owner, TenantRole.Staff);
        var staffForm = PlanForm("Staff", "pricier", "10", sell: true);
        staffForm["__RequestVerificationToken"] = token;
        using (var denied = await owner.PostAsync($"{RatePlanActions}/Update/{id}", new FormUrlEncodedContent(staffForm)))
        {
            Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
            Assert.Contains("AccessDenied", denied.Headers.Location!.OriginalString);
        }
        await AssertPlanAsync(host, hotel, id, "Erken rezervasyon", 0, sell: false);
    }

    private static async Task<int> SeedPlanAsync(IsolatedSaasHost host, Hotel hotel, string name, decimal percent)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var plan = new RatePlan { Name = name, AdjustmentPercent = percent, NonRefundable = true,
            BoardType = BoardType.BedAndBreakfast, IsActive = true, SortOrder = 1 };
        db.RatePlans.Add(plan);
        await db.SaveChangesAsync();
        return plan.Id;
    }

    private static Dictionary<string, string> PlanForm(string name, string direction, string percent, bool sell)
    {
        var form = new Dictionary<string, string>
        {
            ["Name"] = name, ["priceDirection"] = direction, ["AdjustmentPercent"] = percent, ["NonRefundable"] = "true", ["IsActive"] = "true",
            ["SortOrder"] = "1", ["BoardType"] = "BedAndBreakfast", ["IncludesNote"] = "Kahvaltı 08-10", ["offer"] = "breakfast"
        };
        if (sell) form["SellOnChannels"] = "true";
        return form;
    }

    private static async Task<HttpResponseMessage> PartialPostAsync(HttpClient client, string action, Dictionary<string, string> form)
    {
        form["__RequestVerificationToken"] = IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(client, RatePlanPage), "__RequestVerificationToken");
        using var request = new HttpRequestMessage(HttpMethod.Post, action) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        request.Headers.Add("X-Partial-Submit", "1");
        return await client.SendAsync(request);
    }

    private static string InputValue(string html, string id)
    {
        var tag = Regex.Match(html, $"<input\\b[^>]*\\bid=\"{Regex.Escape(id)}\"[^>]*>", RegexOptions.Singleline).Value;
        Assert.False(string.IsNullOrEmpty(tag), id);
        return Regex.Match(tag, "\\bvalue=\"([^\"]*)\"").Groups[1].Value;
    }

    private static async Task AssertPlanAsync(IsolatedSaasHost host, Hotel hotel, int id, string name, decimal percent, bool sell)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        var plan = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().RatePlans.AsNoTracking().SingleAsync(p => p.Id == id);
        Assert.Equal(name, plan.Name);
        Assert.Equal(percent, plan.AdjustmentPercent);
        Assert.Equal(sell, plan.SellOnChannels);
    }
}
