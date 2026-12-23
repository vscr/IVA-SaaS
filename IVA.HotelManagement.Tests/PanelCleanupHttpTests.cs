extern alias WebHost;

using System.Net;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Panel sadeleştirme (16.11.2026) uçtan uca: gerçek MVC/çerez/antiforgery, yeni ve atılacak PostgreSQL veritabanı, dış HTTP yok.
// 1) Tesis Kimliği kaldırıldı, alanlar Ana Sayfa ve Marka'da. 2) Personel silme. 3) iCal senkron limiti tek genel ayar.
// Döviz kuru anahtarı otel bazlı, platform otel detayında: ExchangeRateHotelKeyHttpTests.
public sealed class PanelCleanupHttpTests
{
    private sealed record Hotel(Guid Id, string Host, string Email);

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PropertyIdentityFieldsLiveOnBrandingAndOldAddressRedirects()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await HotelAsync(host, "cleanup-identity");
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);

        using (var moved = await owner.GetAsync("/Admin/PropertyIdentity"))
        {
            Assert.Equal(HttpStatusCode.MovedPermanently, moved.StatusCode);
            Assert.Equal("/Admin/Branding#businessIdentity", moved.Headers.Location!.OriginalString);
        }
        var branding = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/Branding"));
        Assert.Contains("id=\"businessIdentity\"", branding);
        foreach (var field in new[] { "name=\"siteName\"", "name=\"businessName\"", "name=\"businessType\"", "name=\"tagline\"", "name=\"footerText\"" })
            Assert.Contains(field, branding);
        Assert.DoesNotContain("/Admin/PropertyIdentity", branding);
        Assert.DoesNotContain("Tesis Kimliği", branding);

        using (var saved = await IsolatedSaasHost.PostAsync(owner, "/Admin/Branding", "/Admin/Branding/UpdateBusinessIdentity", new()
               {
                   ["siteName"] = "Çamlık Bungalov", ["businessName"] = "Çamlık Turizm", ["businessType"] = "Hotel",
                   ["tagline"] = "Doğanın içinde", ["footerText"] = "Alt bilgi", ["returnTab"] = "marka"
               }))
        {
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
            Assert.Equal("/Admin/Branding", saved.Headers.Location!.OriginalString);
        }
        await using (var scope = await TenantScopeAsync(host, hotel))
        {
            var settings = scope.ServiceProvider.GetRequiredService<ISiteSettingService>();
            Assert.Equal("Çamlık Bungalov", await settings.GetValueAsync("site_name"));
            Assert.Equal("Çamlık Turizm", await settings.GetValueAsync("business_name"));
            Assert.Equal("Doğanın içinde", await settings.GetValueAsync("site_tagline"));
        }
        // Eski bölüm adresinde POST yok.
        using (var gone = await IsolatedSaasHost.PostAsync(owner, "/Admin/Branding", "/Admin/PropertyIdentity/UpdateBusinessIdentity",
                   new() { ["siteName"] = "X", ["businessName"] = "Y", ["businessType"] = "Hotel" }))
            Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task OwnerDeletesStaffWhoThenCannotSignInWhileSelfAndOwnerStay()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await HotelAsync(host, "cleanup-staff");
        var other = await HotelAsync(host, "cleanup-other");
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);

        const string staffEmail = "staff@cleanup.test";
        const string sharedEmail = "shared@cleanup.test";
        foreach (var (email, name) in new[] { (staffEmail, "Ayşe Personel"), (sharedEmail, "Paylaşılan Hesap") })
            using (var added = await IsolatedSaasHost.PostAsync(owner, "/Admin/Personnel", "/Admin/Personnel/Add", new()
                   { ["FullName"] = name, ["Email"] = email, ["NewPassword"] = IsolatedSaasHost.Password, ["Role"] = "Staff" }))
                Assert.Equal(HttpStatusCode.Redirect, added.StatusCode);
        var (ownerId, staffId, sharedId) = await IdsAsync(host, hotel.Email, staffEmail, sharedEmail);
        // Paylaşılan hesap başka bir otelin de personeli.
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.TenantMemberships.Add(new TenantMembership { TenantId = other.Id, UserId = sharedId, Role = TenantRole.Staff, IsActive = true });
            await db.SaveChangesAsync();
        }
        var personnelPage = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/Personnel"));
        Assert.Contains("action=\"/Admin/Personnel/Delete\"", personnelPage);
        Assert.Contains("data-confirm=\"Ayşe Personel personel listesinden silinsin mi?", personnelPage);
        // Sahibin satırında silme yok (yalnız iki personel satırında).
        Assert.Equal(2, personnelPage.Split("action=\"/Admin/Personnel/Delete\"").Length - 1);

        using var staff = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(staff, staffEmail);
        var staffPage = await IsolatedSaasHost.PageAsync(staff, "/Admin/Calendar");

        // Personel (sahip olmayan) silemez; antiforgery'siz istek reddedilir.
        using (var refused = await staff.PostAsync("/Admin/Personnel/Delete", Form(("userId", sharedId),
                   ("__RequestVerificationToken", IsolatedSaasHost.Input(staffPage, "__RequestVerificationToken")))))
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        using (var noToken = await owner.PostAsync("/Admin/Personnel/Delete", Form(("userId", staffId))))
            Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        Assert.Equal(3, await MembershipCountAsync(host, hotel.Id));

        // Kendini silemez (sahip her otelde tek ve tam yetkili kalır).
        using (var self = await IsolatedSaasHost.PostAsync(owner, "/Admin/Personnel", "/Admin/Personnel/Delete", new() { ["userId"] = ownerId }))
            Assert.Equal(HttpStatusCode.Redirect, self.StatusCode);
        Assert.Contains(("error", "Kendi üyeliğinizi silemezsiniz."), ToastNotificationTests.Toasts(await IsolatedSaasHost.PageAsync(owner, "/Admin/Personnel")));
        Assert.Equal(3, await MembershipCountAsync(host, hotel.Id));

        // Personeli sil: listeden çıkar, açık oturumu düşer, yeniden giriş yapamaz; hesap anonimleşir ve kilitlenir.
        using (var deleted = await IsolatedSaasHost.PostAsync(owner, "/Admin/Personnel", "/Admin/Personnel/Delete", new() { ["userId"] = staffId }))
            Assert.Equal(HttpStatusCode.Redirect, deleted.StatusCode);
        var after = await IsolatedSaasHost.PageAsync(owner, "/Admin/Personnel");
        Assert.Contains(("success", "Ayşe Personel personel listesinden silindi; artık panele giriş yapamaz."), ToastNotificationTests.Toasts(after));
        Assert.DoesNotContain(staffEmail, after);
        using (var session = await staff.GetAsync("/Admin/Calendar"))
        {
            Assert.Equal(HttpStatusCode.Redirect, session.StatusCode);
            Assert.StartsWith("/Admin/Login", session.Headers.Location!.PathAndQuery());
        }
        using var again = host.Client(hotel.Host);
        using (var login = await IsolatedSaasHost.PostAsync(again, "/Admin/Login", "/Admin/Login",
                   new() { ["Email"] = staffEmail, ["Password"] = IsolatedSaasHost.Password }))
        {
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            Assert.Contains("E-posta veya şifre hatalı.", WebUtility.HtmlDecode(await login.Content.ReadAsStringAsync()));
        }
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var closed = (await users.FindByIdAsync(staffId))!;
            Assert.Equal("Ayşe Personel", closed.FullName); // geçmiş için ad kalır
            Assert.EndsWith("@personel-silindi.invalid", closed.Email);
            Assert.Null(closed.PasswordHash);
            Assert.True(await users.IsLockedOutAsync(closed));
            Assert.Null(await users.FindByEmailAsync(staffEmail));
        }

        // Aynı e-posta ile yeniden eklenebilir (yeni hesap).
        using (var readded = await IsolatedSaasHost.PostAsync(owner, "/Admin/Personnel", "/Admin/Personnel/Add", new()
               { ["FullName"] = "Ayşe Yeniden", ["Email"] = staffEmail, ["NewPassword"] = IsolatedSaasHost.Password, ["Role"] = "Staff" }))
            Assert.Equal(HttpStatusCode.Redirect, readded.StatusCode);
        Assert.NotEqual(staffId, (await IdsAsync(host, hotel.Email, staffEmail, sharedEmail)).Staff);

        // Başka otelde de üye olan hesap: yalnız bu otelin üyeliği silinir, hesap ve diğer otel üyeliği dokunulmaz.
        string? sharedStamp;
        await using (var scope = host.Services.CreateAsyncScope())
            sharedStamp = (await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByIdAsync(sharedId))!.SecurityStamp;
        using (var deleted = await IsolatedSaasHost.PostAsync(owner, "/Admin/Personnel", "/Admin/Personnel/Delete", new() { ["userId"] = sharedId }))
            Assert.Equal(HttpStatusCode.Redirect, deleted.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.False(await db.TenantMemberships.AnyAsync(m => m.TenantId == hotel.Id && m.UserId == sharedId));
            Assert.True(await db.TenantMemberships.AnyAsync(m => m.TenantId == other.Id && m.UserId == sharedId && m.IsActive));
            var shared = await db.Users.AsNoTracking().SingleAsync(u => u.Id == sharedId);
            Assert.Equal(sharedEmail, shared.Email);
            Assert.Equal(sharedStamp, shared.SecurityStamp);
            Assert.NotNull(shared.PasswordHash);
        }
        // Sahip silinemez: üyelik ve rol aynı.
        await using (var scope = host.Services.CreateAsyncScope())
            Assert.True(await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().TenantMemberships
                .AnyAsync(m => m.TenantId == hotel.Id && m.UserId == ownerId && m.Role == TenantRole.Owner && m.IsActive));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task IcalSyncLimitIsOneGeneralSettingDerivedFromOldPerChannelValues()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await HotelAsync(host, "cleanup-ical");
        await using (var scope = await TenantScopeAsync(host, hotel))
        {
            var settings = scope.ServiceProvider.GetRequiredService<ISiteSettingService>();
            await settings.SetValueAsync("ical_airbnb_sync_months", "4");
            await settings.SetValueAsync("ical_booking_sync_months", "9");
        }
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);

        var page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/Calendar/IcalSettings"));
        Assert.Contains("name=\"syncMonths\" value=\"9\"", page); // en geniş eski değer
        Assert.DoesNotContain("airbnbSyncMonths", page);
        Assert.DoesNotContain("bookingSyncMonths", page);

        // Eylem eski öznitelik rotasını korur (/UpdateSyncLimits; RoomCodeRenameHttpTests'teki /UpdateIcalUrls gibi).
        const string action = "/UpdateSyncLimits";
        Assert.Contains("action=\"/UpdateSyncLimits\"", page);
        using (var noToken = await owner.PostAsync(action, Form(("syncMonths", "3"))))
            Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        using (var saved = await IsolatedSaasHost.PostAsync(owner, "/Admin/Calendar/IcalSettings", action, new() { ["syncMonths"] = "3" }))
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        await using (var scope = await TenantScopeAsync(host, hotel))
        {
            var settings = scope.ServiceProvider.GetRequiredService<ISiteSettingService>();
            Assert.Equal("3", await settings.GetValueAsync(IcalSyncWindow.SettingKey));
            Assert.Equal("4", await settings.GetValueAsync("ical_airbnb_sync_months")); // eski anahtarlar yazılmaz
            Assert.Equal("9", await settings.GetValueAsync("ical_booking_sync_months"));
            Assert.Equal(3, IcalSyncWindow.FromSettings(await settings.GetAllAsync()));
        }
        Assert.Contains("name=\"syncMonths\" value=\"3\"", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/Calendar/IcalSettings")));
        using (var clamped = await IsolatedSaasHost.PostAsync(owner, "/Admin/Calendar/IcalSettings", action, new() { ["syncMonths"] = "99" }))
            Assert.Equal(HttpStatusCode.Redirect, clamped.StatusCode);
        Assert.Contains("name=\"syncMonths\" value=\"24\"", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/Calendar/IcalSettings")));
    }

    // ---------- yardımcılar ----------

    private static FormUrlEncodedContent Form(params (string Key, string Value)[] fields) =>
        new(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));

    private static async Task<int> MembershipCountAsync(IsolatedSaasHost host, Guid tenantId)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().TenantMemberships.CountAsync(m => m.TenantId == tenantId);
    }

    private static async Task<(string Owner, string Staff, string Shared)> IdsAsync(IsolatedSaasHost host, string owner, string staff, string shared)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        return ((await users.FindByEmailAsync(owner))!.Id, (await users.FindByEmailAsync(staff))!.Id, (await users.FindByEmailAsync(shared))!.Id);
    }

    private static async Task<AsyncServiceScope> TenantScopeAsync(IsolatedSaasHost host, Hotel hotel)
    {
        var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        return scope;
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
        return new(result.Tenant.Id, domain.Host, slug + "@example.test");
    }
}

internal static class UriPathExtensions
{
    public static string PathAndQuery(this Uri uri) => uri.IsAbsoluteUri ? uri.PathAndQuery : uri.OriginalString;
}
