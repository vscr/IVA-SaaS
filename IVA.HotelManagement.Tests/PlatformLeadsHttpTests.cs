extern alias WebHost;

using System.Net;
using System.Text;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using IntakeOptions = WebHost::IVA.HotelManagement.Web.Platform.PlatformLeadIntakeOptions;
using Intake = WebHost::IVA.HotelManagement.Web.Platform.PlatformLeadIntake;

namespace IVA.HotelManagement.Tests;

// Tanıtım sitesi → platform potansiyel müşteri ucu ve süper-admin konsolu (kullanıcı onaylı görev, 04.11.2026).
public sealed partial class TenantHttpIsolationAcceptanceTests
{
    // Sentetik test değeri; gerçek token kullanıcı tarafından üretilir ve depoya girmez.
    private const string LeadToken = "synthetic-lead-intake-token-0123456789abcdef";
    private const string LeadsApi = "/api/platform/leads";

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PlatformLeadIntakeNeedsTokenValidBodyPlatformHostAndRateLimitAndShowsInOwnerConsole()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true, configureServices: services =>
            services.Configure<IntakeOptions>(o => { o.IntakeToken = LeadToken; o.PermitPerMinute = 8; }));
        var a = await HotelAsync(host, "leads-http-a");
        using var site = host.Client(IsolatedSaasHost.PlatformHost);

        using (var anonymous = await site.PostAsync(LeadsApi, LeadJson(LeadBody())))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.Equal("Bearer", anonymous.Headers.WwwAuthenticate.Single().Scheme);
            Assert.Equal("{\"error\":\"unauthorized\"}", await anonymous.Content.ReadAsStringAsync());
        }
        using (var wrong = await LeadPostAsync(site, LeadBody(), LeadToken + "x")) Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        using (var basic = await LeadPostAsync(site, LeadBody(), LeadToken, scheme: "Basic")) Assert.Equal(HttpStatusCode.Unauthorized, basic.StatusCode);
        // Otel adresinde uç yok (geçerli token ile de).
        using var hotelSite = host.Client(a.Host);
        using (var tenantHost = await LeadPostAsync(hotelSite, LeadBody(), LeadToken)) Assert.Equal(HttpStatusCode.NotFound, tenantHost.StatusCode);

        // Geçerli token: dakikada 8 deneme (otel adresine giden yukarıdaki istek de kotadan sayılır).
        using (var noConsent = await LeadPostAsync(site, LeadBody(consent: "false"), LeadToken))
        {
            Assert.Equal(HttpStatusCode.BadRequest, noConsent.StatusCode);
            Assert.Equal("{\"error\":\"invalid_request\"}", await noConsent.Content.ReadAsStringAsync());
        }
        using (var badEmail = await LeadPostAsync(site, LeadBody(email: "not-an-email"), LeadToken)) Assert.Equal(HttpStatusCode.BadRequest, badEmail.StatusCode);
        using (var malformed = await site.SendAsync(LeadRequest("{\"name\":", LeadToken))) Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        using (var oversized = await LeadPostAsync(site, LeadBody(message: new string('x', 20_000)), LeadToken))
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
        for (var i = 0; i < 2; i++)
            using (var saved = await LeadPostAsync(site, LeadBody(), LeadToken, idempotencyKey: "lead-key-0001"))
            {
                Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
                Assert.True(saved.Headers.CacheControl!.NoStore);
            }
        // Aynı içerik kısa sürede anahtarsız tekrar: yeni kayıt açılmaz.
        using (var repeat = await LeadPostAsync(site, LeadBody(), LeadToken)) Assert.Equal(HttpStatusCode.Created, repeat.StatusCode);
        using (var limited = await LeadPostAsync(site, LeadBody(message: "Başka bir talep"), LeadToken))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
            Assert.StartsWith("{\"success\":false,\"error\":", await limited.Content.ReadAsStringAsync());
        }

        Guid id;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var lead = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().PlatformLeads.SingleAsync();
            id = lead.Id;
            Assert.Equal(("Ayşe Yılmaz", "Sentetik Butik Otel", "ayse@example.test", "+90 555 000 00 00", 12), (lead.Name, lead.HotelName, lead.Email, lead.Phone, lead.RoomCount));
            Assert.Equal(("Kısa bir demo istiyoruz.\nTeşekkürler.", true, "kvkk-2026-11", "/iletisim"), (lead.Message, lead.Consent, lead.ConsentTextVersion, lead.SourcePage));
            Assert.Equal((PlatformLeadStatus.New, "lead-key-0001", ""), (lead.Status, lead.IdempotencyKey, lead.Notes));
            Assert.Equal(new DateTime(2026, 11, 4, 9, 30, 0, DateTimeKind.Utc), lead.SubmittedAtUtc);
        }

        // Konsol: yalnız platform sahibi, yalnız platform host'u.
        const string list = "/Platform/Leads";
        using var anonymousConsole = host.Client(IsolatedSaasHost.PlatformHost);
        Assert.Equal(HttpStatusCode.Redirect, (await anonymousConsole.GetAsync(list)).StatusCode);
        using var nonOwner = host.Client(IsolatedSaasHost.PlatformHost); await IsolatedSaasHost.AssertPlatformLoginRejectedAsync(nonOwner, a.Email);
        foreach (var deniedPath in new[] { list, $"{list}/{id}" })
        {
            using var denied = await nonOwner.GetAsync(deniedPath);
            Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode); Assert.Equal("/Platform/Login", denied.Headers.Location!.AbsolutePath);
        }
        using var hotelOwner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(hotelOwner, a.Email);
        Assert.Equal(HttpStatusCode.NotFound, (await hotelOwner.GetAsync(list)).StatusCode);
        Assert.DoesNotContain("İletişim talepleri", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(hotelOwner, "/Admin/Dashboard")));

        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        var page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, list));
        Assert.Contains($"data-lead-id=\"{id}\"", page);
        Assert.Contains("Sentetik Butik Otel", page);
        Assert.Contains("id=\"nav-leads-new\" title=\"Yeni iletişim talebi\">1<", page);
        Assert.Contains("<h1>İletişim talepleri</h1>", page);
        Assert.Contains("<span>İletişim talepleri</span>", page);
        Assert.DoesNotContain("Potansiyel müşteri", page);
        Assert.Contains("Talepler 12 ay sonra otomatik silinir.", page);
        Assert.Contains($"data-lead-id=\"{id}\"", await IsolatedSaasHost.PageAsync(platform, list + "?q=ayse%40example"));
        Assert.DoesNotContain("data-lead-id", await IsolatedSaasHost.PageAsync(platform, list + "?q=bulunmaz"));
        Assert.DoesNotContain("data-lead-id", await IsolatedSaasHost.PageAsync(platform, list + "?status=Closed"));
        Assert.Contains("href=\"/Platform/Leads\"", await IsolatedSaasHost.PageAsync(platform, "/Platform"));

        var detail = $"{list}/{id}";
        Assert.Contains("Kısa bir demo istiyoruz.", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, detail)));
        using (var noCsrf = await platform.PostAsync(detail + "/Status", new FormUrlEncodedContent(new Dictionary<string, string> { ["status"] = "Contacted" })))
            Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        using (var wrongHost = await hotelOwner.PostAsync(detail + "/Status", new FormUrlEncodedContent(new Dictionary<string, string> { ["status"] = "Contacted" })))
            Assert.Equal(HttpStatusCode.NotFound, wrongHost.StatusCode);
        using (var status = await IsolatedSaasHost.PostAsync(platform, detail, detail + "/Status", new() { ["status"] = "Contacted" }))
            Assert.Equal(HttpStatusCode.Redirect, status.StatusCode);
        using (var note = await IsolatedSaasHost.PostAsync(platform, detail, detail + "/Note", new() { ["note"] = "Salı günü arandı, demo planlandı." }))
            Assert.Equal(HttpStatusCode.Redirect, note.StatusCode);
        var updated = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, detail));
        Assert.Contains("Salı günü arandı, demo planlandı.", updated);
        Assert.Contains(IsolatedSaasHost.PlatformEmail, updated);
        Assert.DoesNotContain("id=\"nav-leads-new\"", updated);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var lead = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().PlatformLeads.SingleAsync();
            Assert.Equal((PlatformLeadStatus.Contacted, IsolatedSaasHost.PlatformEmail), (lead.Status, lead.UpdatedBy));
            Assert.NotNull(lead.UpdatedAtUtc);
        }

        using (var unconfirmed = await IsolatedSaasHost.PostAsync(platform, detail, detail + "/Delete", new()))
            Assert.Equal(HttpStatusCode.Redirect, unconfirmed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await platform.GetAsync(detail)).StatusCode);
        using (var deleted = await IsolatedSaasHost.PostAsync(platform, detail, detail + "/Delete", new() { ["confirm"] = "yes" }))
            Assert.Equal(HttpStatusCode.Redirect, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await platform.GetAsync(detail)).StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
            Assert.Empty(await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().PlatformLeads.ToListAsync());
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PlatformLeadIntakeStaysClosedWithoutConfiguredToken()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        using var site = host.Client(IsolatedSaasHost.PlatformHost);
        using var closed = await LeadPostAsync(site, LeadBody(), LeadToken);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, closed.StatusCode);
        Assert.Equal("{\"error\":\"unavailable\"}", await closed.Content.ReadAsStringAsync());
        await using var scope = host.Services.CreateAsyncScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().PlatformLeads.ToListAsync());
    }

    // KVKK saklama süresi (kullanıcı kararı 04.11.2026): geliş zamanı 12 aydan eski talepler kalıcı silinir; 0 = varsayılan 12.
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ExpiredPlatformLeadsArePurgedAfterTheRetentionPeriod()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var now = DateTime.UtcNow;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            foreach (var (hotel, received) in new[] { ("Eski", now.AddMonths(-12).AddDays(-1)), ("Sınırda", now.AddMonths(-12).AddHours(1)), ("Yeni", now) })
                db.PlatformLeads.Add(new PlatformLead { Name = "Sentetik", HotelName = hotel, Email = "lead@example.test", Message = "Merhaba",
                    Consent = true, ReceivedAtUtc = received, ContentHash = new string('a', 63) + hotel.Length % 10, Notes = "Not" });
            await db.SaveChangesAsync();
        }
        var scopes = host.Services.GetRequiredService<IServiceScopeFactory>();
        var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        Assert.Equal(1, await WebHost::IVA.HotelManagement.Web.Platform.PlatformLeadRetentionService.RunOnceAsync(scopes, new IntakeOptions { RetentionMonths = 0 }, logger));
        Assert.Equal(0, await WebHost::IVA.HotelManagement.Web.Platform.PlatformLeadRetentionService.RunOnceAsync(scopes, new IntakeOptions(), logger));
        await using (var scope = host.Services.CreateAsyncScope())
            Assert.Equal(["Sınırda", "Yeni"], (await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().PlatformLeads
                .OrderBy(l => l.ReceivedAtUtc).Select(l => l.HotelName).ToListAsync()));
        Assert.Equal(1, await WebHost::IVA.HotelManagement.Web.Platform.PlatformLeadRetentionService.RunOnceAsync(scopes, new IntakeOptions { RetentionMonths = 1 }, logger));
    }

    private static string LeadBody(string consent = "true", string email = "ayse@example.test", string message = "Kısa bir demo istiyoruz.\\r\\nTeşekkürler.") =>
        "{\"name\":\"Ayşe Yılmaz\",\"hotelName\":\"Sentetik Butik Otel\",\"email\":\"" + email + "\",\"phone\":\"+90 555 000 00 00\","
        + "\"roomCount\":\"12\",\"message\":\"" + message + "\",\"consent\":" + consent + ",\"consentTextVersion\":\"kvkk-2026-11\","
        + "\"sourcePage\":\"/iletisim\",\"submittedAt\":\"2026-11-04T12:30:00+03:00\",\"website\":\"\"}";

    private static StringContent LeadJson(string body) => new(body, Encoding.UTF8, "application/json");

    private static HttpRequestMessage LeadRequest(string body, string token, string scheme = "Bearer", string? idempotencyKey = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, LeadsApi) { Content = LeadJson(body) };
        request.Headers.TryAddWithoutValidation("Authorization", scheme + " " + token);
        if (idempotencyKey != null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        return request;
    }

    private static Task<HttpResponseMessage> LeadPostAsync(HttpClient client, string body, string token, string scheme = "Bearer", string? idempotencyKey = null)
        => client.SendAsync(LeadRequest(body, token, scheme, idempotencyKey));
}

public sealed class PlatformLeadRulesTests
{
    private static PlatformLeadInput Input(string? name = "Ayşe Yılmaz", string? hotel = "Sentetik Otel", string? email = "ayse@example.test",
        string? phone = null, int? rooms = null, string? message = "Merhaba", bool? consent = true, string? key = null)
        => new(name, hotel, email, phone, rooms, message, consent, null, null, null, key);

    [Fact]
    public void ValidLeadIsTrimmedAndHashedOnContent()
    {
        var lead = PlatformLeadService.Normalize(Input(name: "  Ayşe  ", email: " Ayse@Example.test ", message: " Merhaba\r\nDünya "));
        Assert.Equal(("Ayşe", "Ayse@Example.test", "Merhaba\nDünya"), (lead.Name, lead.Email, lead.Message));
        Assert.Equal(64, lead.ContentHash.Length);
        Assert.Equal(lead.ContentHash, PlatformLeadService.Normalize(Input(email: "ayse@example.TEST", message: "Merhaba\nDünya")).ContentHash);
        Assert.NotEqual(lead.ContentHash, PlatformLeadService.Normalize(Input(message: "Başka")).ContentHash);
    }

    // Site formu JS'siz gönderimde "\r\n" yollar; tek "\r" de kabul edilir. Hepsi "\n" olarak saklanır, mükerrer özeti aynıdır.
    [Theory]
    [InlineData("Birinci satır\r\nİkinci satır\r\n\r\nÜçüncü")]
    [InlineData("Birinci satır\rİkinci satır\r\rÜçüncü")]
    [InlineData("Birinci satır\r\nİkinci satır\r\rÜçüncü")]
    [InlineData("Birinci satır\nİkinci satır\n\nÜçüncü")]
    public void FormLineBreaksAreStoredAsNewLines(string message)
    {
        var lead = PlatformLeadService.Normalize(Input(message: message));
        Assert.Equal("Birinci satır\nİkinci satır\n\nÜçüncü", lead.Message);
        Assert.Equal(PlatformLeadService.Normalize(Input(message: "Birinci satır\nİkinci satır\n\nÜçüncü")).ContentHash, lead.ContentHash);
    }

    public static TheoryData<PlatformLeadInput> InvalidInputs() => new()
    {
        Input(name: null), Input(name: "A"), Input(name: new string('a', 101)), Input(name: "Ayşe\u0007"),
        Input(hotel: ""), Input(hotel: new string('h', 151)),
        Input(email: null), Input(email: "ayse"), Input(email: "ayse@example"), Input(email: "a b@example.test"), Input(email: "<a@example.test>"),
        Input(phone: "abc"), Input(phone: "12"), Input(rooms: 0), Input(rooms: 10001),
        Input(message: " "), Input(message: new string('m', 4001)), Input(message: "a\u0000b"),
        Input(consent: false), Input(consent: null), Input(key: "short"), Input(key: "has space in key 1")
    };

    [Theory]
    [MemberData(nameof(InvalidInputs))]
    public void InvalidLeadIsRejected(PlatformLeadInput input) => Assert.Throws<ArgumentException>(() => PlatformLeadService.Normalize(input));

    [Fact]
    public void TokenIsComparedOnlyWhenLongEnoughAndUsesBearerScheme()
    {
        var options = new IntakeOptions { IntakeToken = LeadTokenFor(32) };
        Assert.True(options.Enabled);
        Assert.False(new IntakeOptions { IntakeToken = LeadTokenFor(31) }.Enabled);
        Assert.False(new IntakeOptions().Enabled);
        Assert.True(Intake.Authorized(Request("Bearer " + LeadTokenFor(32)), options));
        Assert.True(Intake.Authorized(Request("bearer " + LeadTokenFor(32)), options));
        Assert.False(Intake.Authorized(Request("Bearer " + LeadTokenFor(33)), options));
        Assert.False(Intake.Authorized(Request(LeadTokenFor(32)), options));
        Assert.False(Intake.Authorized(Request("Bearer "), options));
        Assert.False(Intake.Authorized(Request(null), options));
        Assert.False(Intake.Authorized(Request("Bearer " + LeadTokenFor(31)), new IntakeOptions { IntakeToken = LeadTokenFor(31) }));
    }

    [Theory]
    [InlineData(null, 12)]
    [InlineData(0, 12)]
    [InlineData(-5, 12)]
    [InlineData(1, 1)]
    [InlineData(24, 24)]
    [InlineData(500, 120)]
    public void RetentionDefaultsToTwelveMonthsAndCannotBeTurnedOff(int? configured, int effective)
        => Assert.Equal(effective, new IntakeOptions { RetentionMonths = configured }.EffectiveRetentionMonths);

    private static string LeadTokenFor(int length) => new('t', length);

    private static HttpRequest Request(string? authorization)
    {
        var http = new DefaultHttpContext();
        if (authorization != null) http.Request.Headers.Authorization = authorization;
        return http.Request;
    }
}
