using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class LegacyGuestLinkHttpTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task InvalidLegacyConfirmationPdfAndCheckoutMatchCanonicalInvalidPages()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var a = await Seed(host, "legacy-invalid");
        using var client = host.Client(a.Host);
        foreach (var path in new[] { $"/Reservation/Confirmation/{a.Id}", $"/Reservation/ConfirmationPdf/{a.Id}", $"/Payment/Checkout/{a.Id}" })
        {
            using var canonical = await client.GetAsync(path + "?t=invalid-synthetic-token");
            using var legacy = await client.GetAsync(path + "?access=invalid-synthetic-token");
            Assert.Equal(canonical.StatusCode, legacy.StatusCode);
            Assert.Equal(canonical.Content.Headers.ContentType?.MediaType, legacy.Content.Headers.ContentType?.MediaType);
            var expected = await canonical.Content.ReadAsStringAsync();
            var actual = await legacy.Content.ReadAsStringAsync();
            Assert.Equal(expected.Contains("page-header"), actual.Contains("page-header"));
            Assert.Equal(expected.Contains("<title>"), actual.Contains("<title>"));
            Assert.DoesNotContain("invalid-synthetic-token", actual);
        }
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("/Reservation/Track?id=not-a-guid")]
    [InlineData("/tr/Reservation/Track?id=not-a-guid")]
    [InlineData("/Reservation/Track/not-a-guid")]
    [InlineData("/tr/Reservation/Track/not-a-guid")]
    public async Task InvalidTrackingInternalSentinelNeverAppearsInPageOrLogs(string path)
    {
        var logs = new SecretLogProbe();
        await using var host = await IsolatedSaasHost.StartAsync(configureServices: s => s.AddSingleton<ILoggerProvider>(logs));
        var a = await Seed(host, "legacy-track-invalid");
        using var client = host.Client(a.Host);
        using var canonical = await client.GetAsync("/Reservation/Track?t=invalid-synthetic-token");
        using var response = await client.GetAsync(path);
        Assert.DoesNotContain("invalid-legacy-link", response.Headers.Location?.OriginalString ?? "");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(canonical.StatusCode, response.StatusCode);
        Assert.Equal(canonical.Content.Headers.ContentType?.MediaType, response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("TrackLookup", await response.Content.ReadAsStringAsync());
        Assert.DoesNotContain("invalid-legacy-link", await response.Content.ReadAsStringAsync());
        Assert.DoesNotContain(logs.Lines, l => l.Contains("invalid-legacy-link", StringComparison.Ordinal));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PlatformHostNeverResolvesLegacyLinks()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var a = await Seed(host, "legacy-platform");
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        foreach (var path in new[] { $"/Reservation/Confirmation/{a.Id}?access={a.Token}",
                     $"/Reservation/ConfirmationPdf/{a.Id}?access={a.Token}", $"/Reservation/Track?id={a.Token}",
                     $"/Payment/Checkout/{a.Id}?access={a.Token}" })
        {
            using var response = await platform.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Null(response.Headers.Location);
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ImportedGuidLinksIgnoreOldIdsAndKeepHostLanguageAndGroupBoundaries()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var a = await Seed(host, "legacy-a");
        var b = await Seed(host, "legacy-b");
        using var client = host.Client(a.Host);
        foreach (var lang in new[] { "", "/tr", "/en", "/ar" })
        {
            foreach (var action in new[] { "Confirmation", "ConfirmationPdf" })
            {
                await Redirect(client, $"{lang}/Reservation/{action}/{b.Id}?access={a.Token}&extraIds={b.Id}",
                    $"{lang}/Reservation/{action}/{a.Id}?t={a.Token}");
                await Redirect(client, $"{lang}/Reservation/{action}/999999?access={a.Token}",
                    $"{lang}/Reservation/{action}/{a.Id}?t={a.Token}");
            }
            await Redirect(client, $"{lang}/Reservation/Track?id={a.Token}", $"{lang}/Reservation/Track?t={a.Token}");
            await Redirect(client, $"{lang}/Reservation/Track/{a.Token}", $"{lang}/Reservation/Track?t={a.Token}");
            foreach (var checkout in new[] { $"/Payment/Checkout/{b.Id}?access=", $"/Payment/Checkout?reservationId={b.Id}&access=" })
                await Redirect(client, lang + checkout + a.Token, $"{lang}/Reservation/Confirmation/{a.Id}?t={a.Token}");
        }
        foreach (var token in new[] { b.Token, "not-a-guid", "", Guid.Empty.ToString("D"), Guid.NewGuid().ToString("D") })
        {
            foreach (var path in new[] { $"/Reservation/Confirmation/{a.Id}?access=", $"/Reservation/ConfirmationPdf/{a.Id}?access=",
                         "/Reservation/Track?id=", $"/Payment/Checkout/{a.Id}?access=" })
            {
                using var denied = await client.GetAsync(path + token);
                Assert.Equal(path.Contains("/Track?") ? HttpStatusCode.OK : HttpStatusCode.NotFound, denied.StatusCode);
                Assert.Null(denied.Headers.Location);
                Assert.DoesNotContain(token.Length > 0 ? token : "not-a-guid", await denied.Content.ReadAsStringAsync());
            }
        }
        using var page = await client.GetAsync($"/Reservation/Confirmation/{a.Id}?t={a.Token}&extraIds={b.Id}");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("Synthetic legacy-a", html);
        Assert.Contains("Synthetic grouped room", html);
        Assert.DoesNotContain("Synthetic legacy-b", html);
        Assert.DoesNotContain("Synthetic outsider", html);
        using var calendar = await client.GetAsync("/Room/Calendar/101.ics");
        Assert.Equal(HttpStatusCode.OK, calendar.StatusCode);
        Assert.Equal("text/calendar", calendar.Content.Headers.ContentType!.MediaType);
        var ics = await calendar.Content.ReadAsStringAsync();
        Assert.Contains("BEGIN:VCALENDAR", ics); Assert.Contains("END:VCALENDAR", ics);
        Assert.Contains("BEGIN:VEVENT", ics); Assert.Contains("UID:", ics);
        Assert.DoesNotContain("Synthetic legacy-b", ics);
    }

    private static async Task Redirect(HttpClient client, string oldUrl, string expected)
    {
        using var response = await client.GetAsync(oldUrl);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(expected, response.Headers.Location!.OriginalString);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
    }

    private sealed record Imported(string Host, int Id, string Token);
    private static async Task<Imported> Seed(IsolatedSaasHost host, string slug)
    {
        await using var scope = host.Services.CreateAsyncScope(); var sp = scope.ServiceProvider;
        var result = await sp.GetRequiredService<TenantOnboardingService>().CreateAsync(slug, "Synthetic " + slug,
            slug + "@example.test", IsolatedSaasHost.Password, "Synthetic Owner");
        var catalog = sp.GetRequiredService<TenantCatalogService>();
        var domain = await catalog.AddDomainAsync(result.Tenant.Id, slug + ".localhost");
        await catalog.VerifyDomainAsync(result.Tenant.Id, domain.Id); await catalog.SetActiveAsync(result.Tenant.Id, true);
        await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(result.Tenant.Id);
        await sp.GetRequiredService<ISiteSettingService>().SetValueAsync("setup_completed", "true");
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var tenant = await db.Tenants.SingleAsync(t => t.Id == result.Tenant.Id);
        tenant.AllowedModulesJson = JsonSerializer.Serialize(new[] { ModuleKeys.IcalSync, ModuleKeys.PdfConfirmation });
        var room = new Room { RoomCode = "101", Name = "Synthetic " + slug, BasePrice = 100, IsActive = true };
        var grouped = new Room { RoomCode = "102", Name = "Synthetic grouped room", BasePrice = 100, IsActive = true };
        db.Rooms.AddRange(room, grouped); await db.SaveChangesAsync();
        var token = Guid.NewGuid().ToString("D");
        Reservation Booking(Room r, string access, string name) => new() { RoomId = r.Id, GuestName = name, GuestCount = 1,
            GuestAccessToken = access, ExternalId = "GRP-SYNTHETIC", TotalPrice = 100,
            CheckInDate = DateTime.Today.AddDays(5), CheckOutDate = DateTime.Today.AddDays(6), Status = ReservationStatus.Confirmed };
        var reservation = Booking(room, token, "Synthetic " + slug);
        db.Reservations.AddRange(reservation, Booking(grouped, token, "Synthetic grouped room"),
            Booking(grouped, Guid.NewGuid().ToString("D"), "Synthetic outsider"));
        await db.SaveChangesAsync();
        return new(domain.Host, reservation.Id, token);
    }
}
