using System.Net;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Platform otel detayı kısmi kayıt (13.11.2026): partial-submit.js formu fetch ile gönderir (X-Requested-With), sunucunun
// her zamanki yönlendirmesini izler ve dönen Detail sayfasından yalnız işaretli öğeleri değiştirir. Bu test sunucu
// sözleşmesini doğrular: XHR isteği de aynı antiforgery/yetki ile yönlendirilir, yönlendirme bölüm parçasını taşır,
// sonuç mesajı yalnız kısa bildirim verisidir (toast, Views/Shared/_Toasts.cshtml; sayfada bir kez, bölüm içinde ya da
// üst bantta mesaj kutusu yok), kurulum adımları ve hedef kimlikleri sayfadadır.
public sealed class PlatformPartialSubmitHttpTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task SectionSavesReturnToTheirSectionAndReportTheResultAsAToast()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        Guid id;
        await using (var scope = host.Services.CreateAsyncScope())
            id = (await scope.ServiceProvider.GetRequiredService<TenantOnboardingService>()
                .CreateAsync("parca-otel", "Parça Otel", "parca-otel@example.test", IsolatedSaasHost.Password, "Synthetic Owner")).Tenant.Id;

        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        var detail = $"/Platform/{id}";

        var page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, detail));
        Assert.Contains("/js/partial-submit.js", page);
        Assert.Contains($"data-partial-page=\"platform-detail:{id}\"", page);
        Assert.Contains("id=\"setupPanel\"", page);
        Assert.Contains("/js/toast.js", page);
        Assert.Contains("/css/toast.css", page);
        Assert.DoesNotContain("id=\"pfFlash\"", page);
        Assert.Empty(ToastNotificationTests.Toasts(page));
        Assert.Contains($"action=\"/Platform/{id}/General\" data-partial-submit", page);
        Assert.Contains("2 / 5 adım", Between(page, "id=\"setupPanel\"", "id=\"sectionNav\""));

        // Genel: XHR ile gönderilse de normal yönlendirme; parça #genel, mesaj kısa bildirim.
        using (var saved = await XhrPostAsync(platform, detail, detail + "/General", new() { ["name"] = "Parça Otel 2", ["timeZoneId"] = "Europe/Istanbul" }))
        {
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
            Assert.Equal($"{detail}#genel", saved.Headers.Location!.OriginalString);
        }
        page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, detail));
        Assert.Equal([("success", "Genel bilgiler güncellendi.")], ToastNotificationTests.Toasts(page));
        Assert.DoesNotContain("Genel bilgiler güncellendi.", Between(page, "id=\"genel\"", "id=\"adres\""));
        Assert.DoesNotContain("data-partial-notice", page);
        Assert.Contains("Parça Otel 2", Between(page, "id=\"pfCrumbs\"", "</nav>"));

        // Mesaj bir kez gösterilir; yenilemede kaybolur.
        page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, detail));
        Assert.DoesNotContain("Genel bilgiler güncellendi.", page);

        // Adres: parça #adres, mesaj kısa bildirim, kurulum adımı ilerler.
        using (var saved = await XhrPostAsync(platform, detail, detail + "/Address", new() { ["host"] = "parca-otel.localhost" }))
            Assert.Equal($"{detail}#adres", saved.Headers.Location!.OriginalString);
        page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, detail));
        var addressToast = Assert.Single(ToastNotificationTests.Toasts(page));
        Assert.Equal("success", addressToast.Type);
        Assert.StartsWith("Otel adresi ayarlandı.", addressToast.Text);
        Assert.DoesNotContain("Otel adresi ayarlandı.", Between(page, "id=\"adres\"", "id=\"sahip\""));
        Assert.Contains("3 / 5 adım", Between(page, "id=\"setupPanel\"", "id=\"sectionNav\""));

        // Bölüm hatası: sayfa POST yanıtında yeniden çizilir (200), sayfa anahtarı aynıdır; hata bölümde kutu değil,
        // kullanıcı kapatana kadar duran hata bildirimidir.
        using (var refused = await XhrPostAsync(platform, detail, detail + "/General", new() { ["name"] = "", ["timeZoneId"] = "Europe/Istanbul" }))
        {
            Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
            var html = WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync());
            Assert.Contains($"data-partial-page=\"platform-detail:{id}\"", html);
            var toasts = ToastNotificationTests.Toasts(html);
            var error = Assert.Single(toasts);
            Assert.Equal("error", error.Type);
            Assert.DoesNotContain("class=\"alert err\"", Between(html, "id=\"genel\"", "id=\"adres\""));
        }

        // Etkinleştirme sayfa genelidir: parça yok, mesaj kısa bildirim, kurulum paneli boşalır.
        Guid domainId;
        await using (var scope = host.Services.CreateAsyncScope())
            domainId = (await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().TenantDomains.SingleAsync(d => d.TenantId == id)).Id;
        using (var verified = await XhrPostAsync(platform, detail, detail + "/VerifyDomain", new() { ["domainId"] = domainId.ToString() }))
            Assert.Equal($"{detail}#adres", verified.Headers.Location!.OriginalString);
        using (var activated = await XhrPostAsync(platform, detail, detail + "/Active", new() { ["active"] = "true" }))
            Assert.Equal(detail, activated.Headers.Location!.OriginalString);
        page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, detail));
        Assert.Contains(("success", "Otel etkinleştirildi."), ToastNotificationTests.Toasts(page));
        Assert.DoesNotContain("Yayına çıkış", page);
        // Askıya alma tam sayfa kalır (kısmi gönderim işareti yok).
        Assert.DoesNotContain("data-partial-submit", Between(page, "id=\"tehlike\"", "</section>"));

        // Oturumu olmayan XHR isteği giriş sayfasına yönlendirilmez, 401 alır (betik sayfayı yeniler).
        using var anonymous = host.Client(IsolatedSaasHost.PlatformHost);
        using var request = new HttpRequestMessage(HttpMethod.Post, detail + "/General") { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["name"] = "x" }) };
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        using (var denied = await anonymous.SendAsync(request))
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
    }

    private static async Task<HttpResponseMessage> XhrPostAsync(HttpClient client, string page, string action, Dictionary<string, string> form)
    {
        form["__RequestVerificationToken"] = IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(client, page), "__RequestVerificationToken");
        using var request = new HttpRequestMessage(HttpMethod.Post, action) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        return await client.SendAsync(request);
    }

    private static string Between(string html, string start, string end)
    {
        var from = html.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, start);
        var to = html.IndexOf(end, from + start.Length, StringComparison.Ordinal);
        Assert.True(to > from, end);
        return html[from..to];
    }
}
