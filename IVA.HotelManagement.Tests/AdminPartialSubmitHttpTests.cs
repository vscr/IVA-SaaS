extern alias WebHost;

using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Xunit;
using AjaxRequest = WebHost::IVA.HotelManagement.Web.Infrastructure.AjaxRequest;
using FlashFilter = WebHost::IVA.HotelManagement.Web.Filters.AdminFlashSectionFilter;
using ReservationAdmin = WebHost::IVA.HotelManagement.Web.Controllers.Admin.ReservationManagementController;

namespace IVA.HotelManagement.Tests;

// Otel paneli yerinde kayıt (13.11.2026). partial-submit.js formu fetch ile gönderir (X-Requested-With + X-Partial-Submit)
// ve sunucunun normal yönlendirmesini izler; admin-flash.js bölüm kimliğini gizli "_section" alanıyla ekler. Bu testler
// sunucu sözleşmesini doğrular: yönlendirme bölüm parçasını taşır, sonuç mesajı yalnız kısa bildirim verisidir (toast,
// Views/Shared/_Toasts.cshtml; sayfada tek blok, bir kez gösterilir, sayfaya mesaj kutusu çizilmez), eski AJAX dalları
// kısmi gönderimde JSON dönmez, mesajlar işlemi açıkça söyler, alan hataları alanın altındadır.
public sealed class AdminPartialSubmitHttpTests
{
    private sealed record Hotel(Guid Id, string Host, string Email, int Room);

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PanelSavesReturnToTheirSectionWithSpecificMessages()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await HotelAsync(host, "parca-panel");
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);

        // Konaklama Kuralları: en alttaki bilgilendirme notları kartı.
        const string rules = "/Admin/StayRules";
        var page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, rules));
        Assert.Contains("/js/partial-submit.js", page);
        Assert.Contains("/js/admin-flash.js", page);
        Assert.Contains("/js/toast.js", page);
        Assert.DoesNotContain("adminFlash", page);
        Assert.Empty(ToastNotificationTests.Toasts(page));
        Assert.Contains("id=\"reservationInfoCard\" data-flash-section", page);
        Assert.Contains("<form data-partial-submit action=\"/Admin/StayRules/UpdateReservationInfo\"", page);

        var notes = new Dictionary<string, string> { ["returnTab"] = "kurallar", ["infoTr"] = "Otopark ücretsiz.", ["infoEn"] = "", ["infoAr"] = "" };
        using (var saved = await XhrPostAsync(owner, rules, rules + "/UpdateReservationInfo", new(notes) { ["_section"] = "reservationInfoCard" }))
        {
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
            Assert.Equal(rules + "#reservationInfoCard", saved.Headers.Location!.OriginalString);
        }
        page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, rules));
        Assert.Equal([("success", "Bilgilendirme notları kaydedildi.")], ToastNotificationTests.Toasts(page));
        Assert.DoesNotContain("data-notice-for", page);
        Assert.DoesNotContain("data-partial-notice", page);
        // Mesaj bir kez gösterilir (TempData okundu).
        page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, rules));
        Assert.Empty(ToastNotificationTests.Toasts(page));
        Assert.DoesNotContain("Bilgilendirme notları kaydedildi.", page);

        // Bölüm alanı yoksa davranış eskisi gibidir; geçersiz bölüm adı yok sayılır.
        using (var saved = await XhrPostAsync(owner, rules, rules + "/UpdateReservationInfo", new(notes)))
            Assert.Equal(rules, saved.Headers.Location!.OriginalString);
        using (var saved = await XhrPostAsync(owner, rules, rules + "/UpdateReservationInfo", new(notes) { ["_section"] = "x\"><script>" }))
            Assert.Equal(rules, saved.Headers.Location!.OriginalString);
        page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, rules));
        Assert.DoesNotContain("x\"><script>", page);

        // Tanım Listeleri: sekme korunur, pasife alma açıkça söylenir.
        const string lookups = "/Admin/Lookup?tab=expense-categories";
        using (var added = await XhrPostAsync(owner, lookups, "/Admin/Lookup/Create",
                   new() { ["tab"] = "expense-categories", ["name"] = "Bahçe", ["_section"] = "lookupList" }))
            Assert.Equal(lookups + "#lookupList", added.Headers.Location!.OriginalString);
        int categoryId;
        await using (var scope = await TenantScopeAsync(host, hotel))
            categoryId = (await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().ExpenseCategories.SingleAsync(c => c.Name == "Bahçe")).Id;
        using (var updated = await XhrPostAsync(owner, lookups, "/Admin/Lookup/Update/" + categoryId, new()
               { ["tab"] = "expense-categories", ["name"] = "Bahçe", ["sortOrder"] = "10", ["wasActive"] = "true", ["_section"] = "lookupList" }))
            Assert.Equal(lookups + "#lookupList", updated.Headers.Location!.OriginalString);
        page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, lookups));
        Assert.Contains(("success", "\"Bahçe\" kategorisi pasife alındı."), ToastNotificationTests.Toasts(page));
        Assert.Contains("id=\"lookupList\" data-flash-section", page);

        // Ek hizmet: düzenleme ekranında pasife alma listeye satır parçasıyla döner, mesaj işlemi söyler.
        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(hotel.Id, "Synthetic extras", [ModuleKeys.ExtraServices]);
        int extraId;
        await using (var scope = await TenantScopeAsync(host, hotel))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var extra = new ExtraService { Name = "Transfer", PricingType = ExtraServicePricingType.FixedPerReservation, IsActive = true };
            db.ExtraServices.Add(extra);
            await db.SaveChangesAsync();
            extraId = extra.Id;
        }
        var edit = "/Admin/ExtraService/Edit/" + extraId;
        using (var saved = await IsolatedSaasHost.PostAsync(owner, edit, edit, new()
               {
                   ["Id"] = extraId.ToString(), ["PricingType"] = "2", ["IsActive"] = "false", ["SortOrder"] = "0",
                   ["Translations[0].LanguageCode"] = "tr", ["Translations[0].Name"] = "Transfer",
                   ["Translations[1].LanguageCode"] = "en", ["Translations[1].Name"] = "",
                   ["Translations[2].LanguageCode"] = "ar", ["Translations[2].Name"] = ""
               }))
        {
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
            Assert.EndsWith("#es-" + extraId, saved.Headers.Location!.OriginalString);
        }
        page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/ExtraService"));
        Assert.Equal([("success", "\"Transfer\" ek hizmeti pasife alındı.")], ToastNotificationTests.Toasts(page));
        Assert.Contains($"<tr id=\"es-{extraId}\">", page);

        // Boş Türkçe ad: özetin yanında ad alanının altında da.
        using (var rejected = await IsolatedSaasHost.PostAsync(owner, edit, edit, new()
               {
                   ["Id"] = extraId.ToString(), ["PricingType"] = "2", ["IsActive"] = "true", ["SortOrder"] = "0",
                   ["Translations[0].LanguageCode"] = "tr", ["Translations[0].Name"] = "",
                   ["Translations[1].LanguageCode"] = "en", ["Translations[1].Name"] = "",
                   ["Translations[2].LanguageCode"] = "ar", ["Translations[2].Name"] = ""
               }))
        {
            Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
            var html = WebUtility.HtmlDecode(await rejected.Content.ReadAsStringAsync());
            Assert.Contains("<span class=\"field-error\" id=\"esNameError\">Türkçe ek hizmet adı zorunludur.</span>", html);
            Assert.Contains("aria-describedby=\"esNameError\"", html);
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ReservationStatusFromDetailStaysOnTheDetailAndLegacyAjaxStillGetsJson()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await HotelAsync(host, "parca-rez");
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        var legacyId = await ReservationAsync(host, hotel, 20);
        var partialId = await ReservationAsync(host, hotel, 30);

        // Eski AJAX dalı (liste satırı, takvim): JSON döner.
        var legacyDetail = "/Admin/ReservationManagement/Detail/" + legacyId;
        using (var legacy = await XhrPostAsync(owner, legacyDetail, "/Admin/ReservationManagement/UpdateStatus",
                   new() { ["id"] = legacyId.ToString(), ["newStatus"] = ((int)ReservationStatus.Cancelled).ToString() }, partial: false))
        {
            Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
            Assert.Equal("application/json", legacy.Content.Headers.ContentType?.MediaType);
        }

        // Kısmi gönderim: normal yönlendirme (Referer = detay) + bölüm parçası; mesaj iptal alanında.
        var detail = "/Admin/ReservationManagement/Detail/" + partialId;
        var page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, detail));
        Assert.Contains($"id=\"resDetail\" data-partial-page=\"reservation-detail:{partialId}\"", page);
        Assert.Contains("id=\"cancelArea\" data-flash-section", page);
        Assert.Matches("<form data-partial-submit data-partial-targets=\"#resDetail\"[^>]*id=\"detailCancelForm\"", page);
        using (var cancelled = await XhrPostAsync(owner, detail, "/Admin/ReservationManagement/UpdateStatus", new()
               {
                   ["id"] = partialId.ToString(), ["newStatus"] = ((int)ReservationStatus.Cancelled).ToString(),
                   ["refundCardPayments"] = "false", ["cancelWholeGroup"] = "false", ["_section"] = "cancelArea"
               }, referer: new Uri(owner.BaseAddress!, detail).ToString()))
        {
            Assert.Equal(HttpStatusCode.Redirect, cancelled.StatusCode);
            Assert.EndsWith(detail + "#cancelArea", cancelled.Headers.Location!.OriginalString);
        }
        page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, detail));
        Assert.Contains(("success", "Rezervasyon iptal edildi."), ToastNotificationTests.Toasts(page));
        Assert.DoesNotContain("data-notice-for", page);

        // Ters tarih: Çıkış Tarihi alanının altında.
        const string create = "/Admin/ReservationManagement/Create";
        var day = DateTime.Today.AddDays(40).ToString("yyyy-MM-dd");
        using (var rejected = await IsolatedSaasHost.PostAsync(owner, create, create, new()
               {
                   ["RoomId"] = hotel.Room.ToString(), ["CheckInDate"] = day, ["CheckOutDate"] = DateTime.Today.AddDays(39).ToString("yyyy-MM-dd"),
                   ["GuestName"] = "Ters Tarih", ["GuestCount"] = "1", ["ChildCount"] = "0", ["Currency"] = "TL", ["Status"] = "1"
               }))
        {
            Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
            var html = WebUtility.HtmlDecode(await rejected.Content.ReadAsStringAsync());
            Assert.Matches("<span class=\"field-error[^\"]*\" id=\"checkOutError\"[^>]*>Çıkış tarihi girişten sonra olmalı\\.</span>", html);
        }

        // Oturumu olmayan kısmi istek giriş sayfasına yönlendirilmez, 401 alır (betik sayfayı yeniler).
        using var anonymous = host.Client(hotel.Host);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/Admin/StayRules/UpdateReservationInfo")
        { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["infoTr"] = "x" }) };
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        request.Headers.Add("X-Partial-Submit", "1");
        using (var denied = await anonymous.SendAsync(request))
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
    }

    // 14.11.2026: listeden açılan yeni rezervasyon kaydedilince aynı filtre/sıralama/sayfaya ve yeni satıra (#res-{id}) döner;
    // dönüş adresi yalnız yerel olabilir. Düzenle formu ters tarihi Yeni Rezervasyon ile aynı betikle anında yazar.
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ReservationCreateReturnsToTheFilteredListRow()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await HotelAsync(host, "liste-donus");
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);

        const string list = "/Admin/ReservationManagement?Page=2&ExcludeCancelled=true&SortBy=CheckInDate&SortDir=asc";
        var create = "/Admin/ReservationManagement/Create?returnUrl=" + Uri.EscapeDataString(list);
        Assert.Contains($"href=\"{create}\"", await IsolatedSaasHost.PageAsync(owner, list));
        var form = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, create));
        Assert.Equal(list, IsolatedSaasHost.Input(form, "returnUrl"));
        Assert.Contains($"href=\"{list}\"", form); // Listeye Dön
        Assert.True(form.IndexOf("/js/stay-dates.js", StringComparison.Ordinal) is var shared and > 0
            && shared < form.IndexOf("/js/reservation-create.js", StringComparison.Ordinal));

        Dictionary<string, string> Fields(int offset, string returnUrl) => new()
        {
            ["RoomId"] = hotel.Room.ToString(), ["CheckInDate"] = DateTime.Today.AddDays(50 + offset).ToString("yyyy-MM-dd"),
            ["CheckOutDate"] = DateTime.Today.AddDays(51 + offset).ToString("yyyy-MM-dd"), ["GuestName"] = "Liste Donus",
            ["GuestCount"] = "1", ["ChildCount"] = "0", ["Source"] = ReservationSources.Direct, ["PaymentMethod"] = PaymentMethods.Cash,
            ["Status"] = ((int)ReservationStatus.Confirmed).ToString(), ["Currency"] = "TL", ["TotalPrice"] = "100", ["PaidAmount"] = "0",
            ["returnUrl"] = returnUrl
        };
        string location;
        using (var saved = await IsolatedSaasHost.PostAsync(owner, create, "/Admin/ReservationManagement/Create", Fields(0, list)))
        {
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
            location = saved.Headers.Location!.OriginalString;
        }
        Assert.Matches("^" + Regex.Escape(list) + "#res-\\d+$", location);
        foreach (var (offset, foreign) in new[] { (3, "https://evil.example/phish"), (6, "//evil.example/phish") })
            using (var saved = await IsolatedSaasHost.PostAsync(owner, create, "/Admin/ReservationManagement/Create", Fields(offset, foreign)))
            {
                Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
                Assert.Matches("^/Admin/ReservationManagement#res-\\d+$", saved.Headers.Location!.OriginalString);
            }

        var id = location[(location.LastIndexOf("#res-", StringComparison.Ordinal) + 5)..];
        var edit = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, $"/Admin/ReservationManagement/Edit/{id}?returnUrl={Uri.EscapeDataString(list)}"));
        Assert.Contains("/js/stay-dates.js", edit);
        Assert.Contains("StayDates.bind(document.getElementById('CheckInDate'), document.getElementById('CheckOutDate'), document.getElementById('checkOutError'))", edit);
        Assert.Equal(list, IsolatedSaasHost.Input(edit, "returnUrl"));
    }

    [Fact]
    public void PartialSubmitIsNotLegacyAjaxAndSectionNamesAreStrict()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.XRequestedWith = "XMLHttpRequest";
        Assert.True(AjaxRequest.IsLegacyAjax(context.Request));
        context.Request.Headers[AjaxRequest.PartialSubmitHeader] = "1";
        Assert.False(AjaxRequest.IsLegacyAjax(context.Request));
        Assert.False(AjaxRequest.IsLegacyAjax(new DefaultHttpContext().Request));

        Assert.True(FlashFilter.IsValidSection("reservationInfoCard"));
        Assert.True(FlashFilter.IsValidSection("es-12"));
        foreach (var bad in new[] { null, "", "1abc", "a b", "x\"y", "#x", new string('a', 65) })
            Assert.False(FlashFilter.IsValidSection(bad));
    }

    [Fact]
    public void StatusMessagesSayWhatHappened()
    {
        Assert.Equal("Rezervasyon iptal edildi.", ReservationAdmin.StatusChangedMessage(ReservationStatus.Cancelled, "Confirmed"));
        Assert.Equal("Misafirin girişi yapıldı.", ReservationAdmin.StatusChangedMessage(ReservationStatus.CheckedIn, "Confirmed"));
        Assert.Equal("Misafirin çıkışı yapıldı.", ReservationAdmin.StatusChangedMessage(ReservationStatus.CheckedOut, "CheckedIn"));
        Assert.Equal("Gelmedi işareti geri alındı; rezervasyon onaylı.", ReservationAdmin.StatusChangedMessage(ReservationStatus.Confirmed, "NoShow"));
        Assert.Equal("Rezervasyon onaylandı.", ReservationAdmin.StatusChangedMessage(ReservationStatus.Confirmed, "Pending"));
    }

    private static async Task<HttpResponseMessage> XhrPostAsync(HttpClient client, string page, string action,
        Dictionary<string, string> form, bool partial = true, string? referer = null)
    {
        form["__RequestVerificationToken"] = IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(client, page), "__RequestVerificationToken");
        using var request = new HttpRequestMessage(HttpMethod.Post, action) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        if (partial) request.Headers.Add("X-Partial-Submit", "1");
        if (referer != null) request.Headers.Referrer = new Uri(referer);
        return await client.SendAsync(request);
    }

    private static async Task<AsyncServiceScope> TenantScopeAsync(IsolatedSaasHost host, Hotel hotel)
    {
        var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        return scope;
    }

    private static async Task<int> ReservationAsync(IsolatedSaasHost host, Hotel hotel, int daysAhead)
    {
        await using var scope = await TenantScopeAsync(host, hotel);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var day = DateTime.SpecifyKind(DateTime.Today.AddDays(daysAhead), DateTimeKind.Unspecified);
        var reservation = new Reservation
        {
            RoomId = hotel.Room, GuestName = "Synthetic guest", GuestCount = 1, TotalPrice = 1000,
            CheckInDate = day, CheckOutDate = day.AddDays(1), Status = ReservationStatus.Confirmed
        };
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();
        return reservation.Id;
    }

    private static async Task<Hotel> HotelAsync(IsolatedSaasHost host, string slug)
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
        return new(result.Tenant.Id, domain.Host, slug + "@example.test", room.Id);
    }
}
