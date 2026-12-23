using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class FreshTenantHttpAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyDatabasePlatformOwnerDomainSetupAndFirstGuestReservationStayIsolated(bool restrictedDatabaseRole)
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: restrictedDatabaseRole);
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        var hotels = new List<(Guid Id, string Host, string Email, int Room)>();
        foreach (var slug in new[] { "fresh-a", "fresh-b" })
        {
            var email = slug + "@example.test";
            using var create = await IsolatedSaasHost.PostAsync(platform, "/Platform/New", "/Platform/Create", new()
            {
                ["slug"] = slug, ["name"] = "Synthetic " + slug, ["ownerEmail"] = email,
                ["ownerFullName"] = "Synthetic Owner", ["ownerPassword"] = IsolatedSaasHost.Password, ["kind"] = "live"
            });
            Assert.Equal(HttpStatusCode.Redirect, create.StatusCode);
            await using var scope = host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var tenant = await db.Tenants.SingleAsync(t => t.Slug == slug);
            Assert.False(tenant.IsActive);
            Assert.False(tenant.ChannexWebhookEnabled);
            Assert.Equal("[]", tenant.AllowedModulesJson);
            Assert.Single(await db.TenantMemberships.Where(m => m.TenantId == tenant.Id && m.Role == TenantRole.Owner).ToListAsync());
            var detail = $"/Platform/{tenant.Id}";
            var domainHost = slug + ".localhost";
            using var client = host.Client(domainHost);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/")).StatusCode);
            await SavePlatformAsync(platform, detail, "Address", new() { ["host"] = domainHost });
            var domain = await db.TenantDomains.SingleAsync(d => d.TenantId == tenant.Id);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/")).StatusCode);
            await SavePlatformAsync(platform, detail, "VerifyDomain", new() { ["domainId"] = domain.Id.ToString() });
            await SavePlatformAsync(platform, detail, "Active", new() { ["active"] = "true" });
            await SavePlatformAsync(platform, detail, "Modules", new() { ["packageName"] = TenantPackages.Premium, ["modules"] = ModuleKeys.PassportOcr });

            // Fresh defaults are provisioned by activation, with no demo hotel or pre-filled room.
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(tenant.Id);
            Assert.Empty(await db.Rooms.ToListAsync());
            Assert.Equal(3, await db.Translations.CountAsync(t => t.Key == "payment.summary_kind_custom"));
            await IsolatedSaasHost.PageAsync(client, "/health");
            await IsolatedSaasHost.PageAsync(client, "/health/");
            Assert.NotEqual("true", (await db.SiteSettings.SingleAsync(s => s.Key == "setup_completed")).Value);
            await IsolatedSaasHost.LoginAsync(client, email);
            var wizard = await IsolatedSaasHost.PageAsync(client, "/Setup");
            Assert.Contains("Adım 1 / 9", wizard);
            // Without a CSRF token nothing is written.
            using var denied = await client.PostAsync("/Setup/Step/1", new FormUrlEncodedContent(new Dictionary<string, string> { ["BusinessName"] = "Invalid" }));
            Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
            // A later step cannot be opened before the earlier ones are saved.
            using (var early = await client.GetAsync("/Setup/Step/5"))
            {
                Assert.Equal(HttpStatusCode.Redirect, early.StatusCode);
                Assert.Equal("/Setup", early.Headers.Location!.OriginalString);
            }
            // Hotel A publishes from the wizard; hotel B opens the panel first and publishes later from the panel.
            var publishNow = slug == "fresh-a";
            using var setup = await SetupWizardDriver.CompleteAsync(client, new SetupWizardDriver.Options
            {
                BusinessName = "Synthetic " + slug, BusinessType = "bungalow", ContactEmail = email,
                RoomTypeName = "Bungalov", CodePrefix = "B", FirstNumber = 1, BasePrice = 1000,
                Iban = " " + SetupWizardDriver.ValidIban + " ",
                Languages = new Dictionary<string, string> { ["en"] = "Bungalow" },
                FinishMode = publishNow ? "publish" : "panel"
            });
            Assert.Equal(HttpStatusCode.Redirect, setup.StatusCode);
            Assert.Equal("/Admin/Dashboard", setup.Headers.Location!.OriginalString);
            // A completed setup never reopens the wizard.
            using (var again = await client.GetAsync("/Setup/Step/1"))
                Assert.Equal("/Admin/Dashboard", again.Headers.Location!.OriginalString);
            if (!publishNow)
            {
                using var unpublished = host.Client(domainHost);
                using (var home = await unpublished.GetAsync("/"))
                {
                    Assert.Equal(HttpStatusCode.Redirect, home.StatusCode);
                    Assert.Equal("/Hazirlaniyor", home.Headers.Location!.OriginalString);
                }
                Assert.Contains("site-publication-notice", await IsolatedSaasHost.PageAsync(client, "/Admin/Dashboard"));
                using var publish = await IsolatedSaasHost.PostAsync(client, "/Admin/SitePublish", "/Admin/SitePublish/Publish", new());
                Assert.Equal(HttpStatusCode.Redirect, publish.StatusCode);
                Assert.DoesNotContain("site-publication-notice", await IsolatedSaasHost.PageAsync(client, "/Admin/Dashboard"));
            }
            db.ChangeTracker.Clear();
            Assert.Equal("true", (await db.SiteSettings.SingleAsync(s => s.Key == "site_published")).Value);
            Assert.Equal(SetupWizardDriver.ValidIbanFormatted, (await db.SiteSettings.SingleAsync(s => s.Key == "payment_bank_iban")).Value);
            Assert.Equal("tr,en", (await db.SiteSettings.SingleAsync(s => s.Key == "site_languages")).Value);
            var grants = ModuleKeys.ReadAllowed((await db.Tenants.SingleAsync(t => t.Id == tenant.Id)).AllowedModulesJson);
            Assert.Contains(ModuleKeys.PassportOcr, grants);
            Assert.DoesNotContain(ModuleKeys.ChannelChannex, grants);
            var room = await db.Rooms.SingleAsync();
            Assert.Equal(tenant.Id, room.TenantId);
            Assert.Equal("B1", room.RoomCode);
            Assert.Equal(1000m, room.BasePrice);
            Assert.Equal("Bungalow", (await db.RoomTypeTranslations.SingleAsync()).Name);
            Assert.Equal("true", (await db.SiteSettings.SingleAsync(s => s.Key == "setup_completed")).Value);
            // 16.11.2026: site adresi platform kaydından gelir; kurulum artık site_base_url yazmaz (docs/TENANT_PLATFORM_ONBOARDING.md "Site adresi").
            Assert.False(await db.SiteSettings.AnyAsync(s => s.Key == "site_base_url"));
            // BULGU-1: the wizard's business type is stored canonically and drives the guest site's structured data.
            Assert.Equal(BusinessTypes.Bungalow, (await db.SiteSettings.SingleAsync(s => s.Key == BusinessTypes.SettingKey)).Value);
            Assert.Equal("LodgingBusiness", (await db.SiteSettings.SingleAsync(s => s.Key == BusinessTypes.SchemaSettingKey)).Value);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/Platform")).StatusCode);
            await IsolatedSaasHost.PageAsync(client, "/Admin/Dashboard");
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/admin/ChannelManager")).StatusCode);

            // Yayın Durumu'nda adres kartı yok; eski kayıt uçları hiçbir yolda yok.
            var publishPage = await IsolatedSaasHost.PageAsync(client, "/Admin/SitePublish");
            Assert.DoesNotContain("id=\"siteAddress\"", publishPage);
            Assert.DoesNotContain("UpdateSiteBaseUrl", publishPage);
            foreach (var oldRoute in new[] { "/Admin/SitePublish/UpdateSiteBaseUrl", "/Admin/SiteSettings/UpdateSiteBaseUrl", "/Admin/PropertyIdentity/UpdateSiteBaseUrl" })
            {
                using var oldPost = await client.PostAsync(oldRoute, new FormUrlEncodedContent(new Dictionary<string, string> { ["baseUrl"] = "https://evil.example.com" }));
                Assert.Equal(HttpStatusCode.NotFound, oldPost.StatusCode);
            }
            // Canonical, robots ve sitemap kökü platformdaki otel adresi (yerel host'ta isteğin portuyla).
            var siteAddress = $"http://{domainHost}:{host.Port}";
            using var guest = host.Client(domainHost);
            var homePage = await IsolatedSaasHost.PageAsync(guest, "/");
            Assert.Contains("\"LodgingBusiness\"", homePage);
            Assert.Contains($"<link rel=\"canonical\" href=\"{siteAddress}/\"", homePage);
            Assert.Contains($"Sitemap: {siteAddress}/sitemap.xml", await IsolatedSaasHost.PageAsync(guest, "/robots.txt"));
            var sitemap = await IsolatedSaasHost.PageAsync(guest, "/sitemap.xml");
            Assert.Contains($"<loc>{siteAddress}/</loc>", sitemap);
            Assert.Contains($"<loc>{siteAddress}/Room/Details/{room.Id}</loc>", sitemap);
            Assert.Contains(siteAddress, await IsolatedSaasHost.PageAsync(client, "/Admin/Seo"));
            // Otel izolasyonu: B'nin sayfaları A'nın adresini asla taşımaz.
            foreach (var other in hotels)
            {
                Assert.DoesNotContain(other.Host, homePage);
                Assert.DoesNotContain(other.Host, sitemap);
            }
            // English was opened in the wizard; Arabic was not, so its prefix falls back to the default language.
            await IsolatedSaasHost.PageAsync(guest, "/en");
            using (var arabic = await guest.GetAsync("/ar/Room?x=1"))
            {
                Assert.Equal(HttpStatusCode.Redirect, arabic.StatusCode);
                Assert.Equal("/Room?x=1", arabic.Headers.Location!.OriginalString);
            }
            var form =await IsolatedSaasHost.PageAsync(guest, "/Reservation/Create");
            using var reservation = await guest.PostAsync("/Reservation/Create", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = IsolatedSaasHost.Input(form, "__RequestVerificationToken"),
                ["RoomId"] = room.Id.ToString(), ["CheckInDate"] = DateTime.Today.AddDays(30).ToString("yyyy-MM-dd"),
                ["CheckOutDate"] = DateTime.Today.AddDays(32).ToString("yyyy-MM-dd"), ["GuestName"] = "Synthetic Guest",
                ["GuestPhone"] = "5550000000", ["GuestEmail"] = "guest@example.test", ["GuestCount"] = "2",
                ["PaymentMethod"] = "BankTransfer", ["AcceptTerms"] = "true",
                ["TermsVersion"] = IsolatedSaasHost.Input(form, "TermsVersion"), ["ExpectedTotal"] = "2000",
                ["ClientRequestId"] = Guid.NewGuid().ToString("N")
            }));
            Assert.Equal(HttpStatusCode.OK, reservation.StatusCode);
            using var reservationResult = JsonDocument.Parse(await reservation.Content.ReadAsStringAsync());
            Assert.True(reservationResult.RootElement.GetProperty("success").GetBoolean(), reservationResult.RootElement.ToString());
            var confirmationUrl = reservationResult.RootElement.GetProperty("redirectUrl").GetString()!;
            var booking = await db.Reservations.SingleAsync();
            Assert.Equal(tenant.Id, booking.TenantId);
            Assert.Equal(2000m, booking.TotalPrice);
            Assert.Equal(0m, booking.PaidAmount);
            Assert.Empty(await db.PaymentEntries.ToListAsync());
            Assert.Contains("t=", confirmationUrl);
            // Sihirbazda girilen hesap, süre uyarısıyla birlikte misafire gösterilir.
            var confirmation = await IsolatedSaasHost.PageAsync(guest, confirmationUrl);
            Assert.Contains(SetupWizardDriver.ValidIbanFormatted, confirmation);
            Assert.Contains("Synthetic Holder", confirmation);
            using var foreignGuest = host.Client(slug == "fresh-a" ? "unknown.localhost" : hotels[0].Host);
            Assert.Equal(HttpStatusCode.NotFound, (await foreignGuest.GetAsync(confirmationUrl)).StatusCode);
            hotels.Add((tenant.Id, domainHost, email, room.Id));
        }

        // A valid Owner account from A is not a member of B and cannot sign in there.
        using var wrongHotel = host.Client(hotels[1].Host);
        using var rejectedLogin = await IsolatedSaasHost.PostAsync(wrongHotel, "/Admin/Login", "/Admin/Login",
            new() { ["Email"] = hotels[0].Email, ["Password"] = IsolatedSaasHost.Password });
        Assert.Equal(HttpStatusCode.OK, rejectedLogin.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await wrongHotel.GetAsync("/Admin/Dashboard")).StatusCode);
        using var hotelA = host.Client(hotels[0].Host);
        await IsolatedSaasHost.LoginAsync(hotelA, hotels[0].Email);
        Assert.Equal(HttpStatusCode.NotFound,
            (await hotelA.GetAsync($"/Admin/RoomManagement/Edit/{hotels[1].Room}")).StatusCode);

        if (restrictedDatabaseRole)
        {
            var completed = new List<Guid>();
            await host.Services.GetRequiredService<TenantJobDispatcher>().RunAsync("role-acceptance", async (services, ct) =>
            {
                var db = services.GetRequiredService<ApplicationDbContext>();
                Assert.Single(await db.Rooms.ToListAsync(ct));
                Assert.Single(await db.Reservations.ToListAsync(ct));
                db.SiteSettings.Add(new SiteSetting { Key = "synthetic_role_job", Value = "verified" });
                await db.SaveChangesAsync(ct);
                completed.Add(db.CurrentTenantId);
            }, CancellationToken.None);
            // Dispatcher catches individual failures: completion of BOTH tenant writes matters.
            Assert.Equal(hotels.Select(h => h.Id).Order(), completed.Order());
        }
    }

    private static async Task SavePlatformAsync(HttpClient client, string detail, string action, Dictionary<string, string> form)
    {
        using var response = await IsolatedSaasHost.PostAsync(client, detail, detail + "/" + action, form);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.DoesNotContain("alert err", await IsolatedSaasHost.PageAsync(client, detail));
    }
}
