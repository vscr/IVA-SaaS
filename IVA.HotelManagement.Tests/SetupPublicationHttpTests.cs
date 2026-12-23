using System.Net;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

/// <summary>
/// Yayın kapısı (sihirbazın "paneli aç, sonra yayınla" seçeneği), panel kök adresi (W-01) ve otel bazlı site dilleri — HTTP.
/// </summary>
public sealed class SetupPublicationHttpTests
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

    private static async Task SetAsync(IsolatedSaasHost host, Hotel hotel, string key, string? value)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        await scope.ServiceProvider.GetRequiredService<ISiteSettingService>().SetValueAsync(key, value);
    }

    private static async Task<string?> GetAsync(IsolatedSaasHost host, Hotel hotel, string key)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().SiteSettings
            .Where(s => s.Key == key).Select(s => s.Value).SingleOrDefaultAsync();
    }

    private static async Task AssertRedirectAsync(HttpClient client, string path, string expected)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(expected, response.Headers.Location!.OriginalString);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AdminRootRedirectsSignedInUsersToPanelAndAnonymousToLoginButStaysNotFoundOnPlatform()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "admin-root", setupCompleted: true);

        foreach (var path in new[] { "/Admin", "/admin", "/Admin/" })
        {
            using var anonymous = host.Client(hotel.Host);
            using var login = await anonymous.GetAsync(path);
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            Assert.StartsWith("/Admin/Login", login.Headers.Location!.PathAndQueryOrOriginal());
        }

        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        await AssertRedirectAsync(owner, "/Admin", "/Admin/Dashboard");
        await AssertRedirectAsync(owner, "/admin", "/Admin/Dashboard");
        await IsolatedSaasHost.PageAsync(owner, "/Admin/Dashboard");

        // Hotel paths stay closed on the platform host and on an unknown host.
        using var platformAnonymous = host.Client(IsolatedSaasHost.PlatformHost);
        Assert.Equal(HttpStatusCode.NotFound, (await platformAnonymous.GetAsync("/Admin")).StatusCode);
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        Assert.Equal(HttpStatusCode.NotFound, (await platform.GetAsync("/Admin")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await platform.GetAsync("/admin")).StatusCode);
        using var unknown = host.Client("unknown.localhost");
        Assert.Equal(HttpStatusCode.NotFound, (await unknown.GetAsync("/Admin")).StatusCode);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task IncompleteSetupKeepsGuestSiteClosedAndSendsPanelToWizard()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "gate-setup", setupCompleted: false);
        using var guest = host.Client(hotel.Host);
        await AssertRedirectAsync(guest, "/", "/Hazirlaniyor");
        await AssertRedirectAsync(guest, "/Room", "/Hazirlaniyor");
        // The coming-soon page answers 503 so search engines do not index the unfinished site.
        using (var comingSoon = await guest.GetAsync("/Hazirlaniyor"))
            Assert.Equal(HttpStatusCode.ServiceUnavailable, comingSoon.StatusCode);

        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        await AssertRedirectAsync(owner, "/Admin/Dashboard", "/Setup");
        Assert.Contains("Adım 1 / 9", await IsolatedSaasHost.PageAsync(owner, "/Setup"));
        // "Save and exit" leaves the wizard on the coming-soon page and resumes at the next step.
        using (var exit = await IsolatedSaasHost.PostAsync(owner, "/Setup/Step/1", "/Setup/Step/1", new()
        {
            ["BusinessName"] = "Synthetic Gate", ["BusinessType"] = "villa", ["ContactEmail"] = hotel.Email,
            ["ContactAddress"] = "Synthetic Cad. 2", ["nav"] = "exit"
        }))
        {
            Assert.Equal(HttpStatusCode.Redirect, exit.StatusCode);
            Assert.Equal("/Hazirlaniyor", exit.Headers.Location!.OriginalString);
        }
        var resumed = await IsolatedSaasHost.PageAsync(owner, "/Setup");
        Assert.Contains("Adım 2 / 9", resumed);
        // The villa default is suggested for the first room type.
        Assert.Equal("Villa", SetupWizardDriver.TryInput(resumed, "Types[0].Name"));
        Assert.Equal("V", SetupWizardDriver.TryInput(resumed, "Types[0].CodePrefix"));
        Assert.Equal("LodgingBusiness", await GetAsync(host, hotel, "business_schema_type"));
        // Step 2 opens the rooms with codes from the suggested prefix.
        await SetupWizardDriver.StepAsync(owner, 2, new()
        {
            ["Types[0].Id"] = "0", ["Types[0].Name"] = "Villa", ["Types[0].Count"] = "2", ["Types[0].CodePrefix"] = "V",
            ["Types[0].FirstNumber"] = "1", ["Types[0].BaseGuestCount"] = "4", ["Types[0].Capacity"] = "6"
        });
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            var codes = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Rooms.OrderBy(r => r.RoomCode).Select(r => r.RoomCode).ToListAsync();
            Assert.Equal(["V1", "V2"], codes);
        }
        // Saving step 2 again updates the same rooms instead of duplicating them.
        var step2 = await IsolatedSaasHost.PageAsync(owner, "/Setup/Step/2");
        await SetupWizardDriver.StepAsync(owner, 2, new()
        {
            ["Types[0].Id"] = SetupWizardDriver.TryInput(step2, "Types[0].Id")!, ["Types[0].Name"] = "Villa", ["Types[0].Count"] = "3",
            ["Types[0].CodePrefix"] = "V", ["Types[0].FirstNumber"] = "1", ["Types[0].BaseGuestCount"] = "4", ["Types[0].Capacity"] = "6"
        });
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(["V1", "V2", "V3"], await db.Rooms.OrderBy(r => r.RoomCode).Select(r => r.RoomCode).ToListAsync());
            Assert.Equal(1, await db.RoomTypes.CountAsync());
        }
        var prices = await IsolatedSaasHost.PageAsync(owner, "/Setup/Step/3");
        await SetupWizardDriver.StepAsync(owner, 3, new()
        {
            ["Types[0].RoomTypeId"] = SetupWizardDriver.TryInput(prices, "Types[0].RoomTypeId")!, ["Types[0].BasePrice"] = "2500,50"
        });
        await SetupWizardDriver.StepAsync(owner, 4, new()
        {
            ["CheckInTime"] = "14:00", ["CheckOutTime"] = "10:00", ["PetsPolicy"] = "allowed", ["SmokingPolicy"] = "not_allowed",
            ["VatRate"] = "10", ["AccommodationRate"] = "2", ["RatesConfirmed"] = "true",
            ["FreeCancellationDays"] = "7", ["PrepaymentNights"] = "1", ["NoShowMaxNights"] = "1"
        });
        using (var invalid = await IsolatedSaasHost.PostAsync(owner, "/Setup/Step/5", "/Setup/Step/5", new()
        {
            ["BankName"] = "Synthetic Bank", ["BankAccountHolder"] = "Synthetic", ["BankIban"] = "TR000000000000000000000001", ["nav"] = "next"
        }))
        {
            Assert.Equal(HttpStatusCode.OK, invalid.StatusCode);
            Assert.Contains("sağlama hanesi", WebUtility.HtmlDecode(await invalid.Content.ReadAsStringAsync()));
        }
        Assert.Null(await GetAsync(host, hotel, "payment_bank_iban"));
        Assert.Equal("14:00", await GetAsync(host, hotel, StayPolicy.CheckInTimeKey));
        Assert.Equal("true", await GetAsync(host, hotel, SetupWizardState.RulesConfirmedKey));
        await AssertRedirectAsync(guest, "/", "/Hazirlaniyor");
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task UnpublishedHotelShowsComingSoonUntilChecklistAllowsPublishing()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var legacy = await SeedAsync(host, "gate-legacy", setupCompleted: true);
        var hotel = await SeedAsync(host, "gate-later", setupCompleted: true);
        await SetAsync(host, hotel, SitePublication.PublishedKey, "false");

        // An existing hotel without the publication key keeps its public site (back-compat).
        using (var legacyGuest = host.Client(legacy.Host))
        {
            await IsolatedSaasHost.PageAsync(legacyGuest, "/");
            await AssertRedirectAsync(legacyGuest, "/Hazirlaniyor", "/");
        }
        using (var legacyOwner = host.Client(legacy.Host))
        {
            await IsolatedSaasHost.LoginAsync(legacyOwner, legacy.Email);
            Assert.DoesNotContain("site-publication-notice", await IsolatedSaasHost.PageAsync(legacyOwner, "/Admin/Dashboard"));
        }

        using var guest = host.Client(hotel.Host);
        await AssertRedirectAsync(guest, "/", "/Hazirlaniyor");
        await AssertRedirectAsync(guest, "/Reservation/Create", "/Hazirlaniyor");

        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        Assert.Contains("site-publication-notice", await IsolatedSaasHost.PageAsync(owner, "/Admin/Dashboard"));
        var checklist = await IsolatedSaasHost.PageAsync(owner, "/Admin/SitePublish");
        Assert.Contains("data-key=\"rooms\" data-ok=\"false\"", checklist);
        // Required items are missing (no rooms, no payment, no company title): publishing is refused.
        using (var refused = await IsolatedSaasHost.PostAsync(owner, "/Admin/SitePublish", "/Admin/SitePublish/Publish", new()))
            Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        Assert.Equal("false", await GetAsync(host, hotel, SitePublication.PublishedKey));
        Assert.Contains("Site yayınlanamadı", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/SitePublish")));
        await AssertRedirectAsync(guest, "/", "/Hazirlaniyor");

        await SetAsync(host, hotel, SitePublication.PublishedKey, "true");
        await IsolatedSaasHost.PageAsync(guest, "/");
        await AssertRedirectAsync(guest, "/Hazirlaniyor", "/");
        Assert.DoesNotContain("site-publication-notice", await IsolatedSaasHost.PageAsync(owner, "/Admin/Dashboard"));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task SiteLanguagesArePerHotelAndDisabledPrefixesFallBackToDefault()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var a = await SeedAsync(host, "lang-a", setupCompleted: true);
        var b = await SeedAsync(host, "lang-b", setupCompleted: true);
        using var owner = host.Client(a.Host);
        await IsolatedSaasHost.LoginAsync(owner, a.Email);
        var settings = await IsolatedSaasHost.PageAsync(owner, "/Admin/SiteLanguages");
        Assert.Contains("id=\"siteLanguages\"", settings);
        using (var save = await IsolatedSaasHost.PostAsync(owner, "/Admin/SiteLanguages", "/Admin/SiteLanguages/UpdateSiteLanguages",
                   new() { ["languages"] = "en", ["returnTab"] = "genel" }))
            Assert.Equal(HttpStatusCode.Redirect, save.StatusCode);
        Assert.Equal("tr,en", await GetAsync(host, a, SiteLanguages.SettingKey));

        using var guestA = host.Client(a.Host);
        await IsolatedSaasHost.PageAsync(guestA, "/en");
        await AssertRedirectAsync(guestA, "/ar", "/");
        await AssertRedirectAsync(guestA, "/ar/Room?checkIn=2030-01-01", "/Room?checkIn=2030-01-01");
        using (var post = await guestA.PostAsync("/ar/Reservation/Create", new FormUrlEncodedContent(new Dictionary<string, string>())))
            Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
        // The Arabic link is not offered on hotel A, while hotel B (no setting) still serves Arabic.
        Assert.DoesNotContain("href=\"/ar", await IsolatedSaasHost.PageAsync(guestA, "/"));
        using var guestB = host.Client(b.Host);
        await IsolatedSaasHost.PageAsync(guestB, "/ar");
        Assert.Null(await GetAsync(host, b, SiteLanguages.SettingKey));
    }
}

internal static class UriTestExtensions
{
    public static string PathAndQueryOrOriginal(this Uri uri) => uri.IsAbsoluteUri ? uri.PathAndQuery : uri.OriginalString;
}
