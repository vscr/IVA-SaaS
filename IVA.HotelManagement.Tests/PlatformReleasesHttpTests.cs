extern alias WebHost;

using System.Net;
using System.Security.Claims;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;
using ReleaseIdentity = WebHost::IVA.HotelManagement.Web.Platform.ReleaseIdentity;

namespace IVA.HotelManagement.Tests;

// Platform "Yayınlar" ekranı (yarı otomatik kurulum, kullanıcı onaylı görev 08.11.2026). Satırları sunucu ajanı yazar;
// burada ajanın yazacağı satırlar doğrudan veritabanına eklenir. GitHub'a ya da sunucuya bağlanılmaz.
public sealed partial class TenantHttpIsolationAcceptanceTests
{
    private const string ReleasesPage = "/Platform/Releases";
    private static readonly string LiveSha = new('a', 40), NewSha = new('b', 40), MigrationSha = new('c', 40),
        FailingSha = new('d', 40), OlderSha = new('e', 40);

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PlatformReleasesAreOwnerOnlyAndApprovalFollowsTheButtonAndSingleActiveRules()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true,
            configureServices: s => s.AddSingleton(new ReleaseIdentity(LiveSha)));
        var a = await HotelAsync(host, "releases-a");
        Dictionary<string, Guid> ids;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var schema = await scope.ServiceProvider.GetRequiredService<ReleaseCandidateService>().ReadSchemaAsync();
            Assert.NotNull(schema);
            Assert.Equal(51, schema!.Count);
            Assert.Equal("20261112172041_AddChannexSoldRatePlans", schema.Last);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var now = DateTime.UtcNow;
            ReleaseCandidate Row(string sha, string message, DateTime committed, ReleaseCandidateStatus status = ReleaseCandidateStatus.Available,
                int passed = 2151, bool migrations = false) => new()
            {
                CommitSha = sha, CommitMessage = message, CommittedAtUtc = committed, ChangedFileCount = 2,
                ChangedFiles = "IVA.HotelManagement.Web/Program.cs\nREADME.md", TestsPassed = passed, TestsTotal = 2151,
                HasNewMigrations = migrations, MigrationNames = migrations ? "20261201000000_SyntheticChange" : "",
                MigrationCount = schema.Count + (migrations ? 1 : 0), LastMigration = migrations ? "20261201000000_SyntheticChange" : schema.Last,
                ArtifactName = "iva-release-" + sha, GitHubRunId = 1, DiscoveredAtUtc = now, Status = status, UpdatedAtUtc = now,
                FinishedAtUtc = status == ReleaseCandidateStatus.Installed ? now.AddHours(-1) : null
            };
            var rows = new[]
            {
                Row(LiveSha, "Canlıdaki sürüm", now.AddHours(-3), ReleaseCandidateStatus.Installed),
                Row(NewSha, "Yeni ekran", now.AddHours(-1)),
                Row(MigrationSha, "Yeni tablo", now.AddHours(-2), migrations: true),
                Row(FailingSha, "Kırık test", now.AddMinutes(-30), passed: 2150),
                Row(OlderSha, "Eski düzeltme", now.AddDays(-2), ReleaseCandidateStatus.Superseded),
            };
            db.ReleaseCandidates.AddRange(rows);
            await db.SaveChangesAsync();
            ids = rows.ToDictionary(r => r.CommitSha, r => r.Id);
        }
        string Approve(string sha) => $"{ReleasesPage}/{ids[sha]}/Approve";

        // Yalnız platform sahibi ve platform host'u; MFA'sız oturum giremez.
        using (var anonymous = host.Client(IsolatedSaasHost.PlatformHost))
        {
            Assert.Equal(HttpStatusCode.Redirect, (await anonymous.GetAsync(ReleasesPage)).StatusCode);
            using var post = await anonymous.PostAsync(Approve(NewSha), new FormUrlEncodedContent(new Dictionary<string, string> { ["confirm"] = "yes" }));
            Assert.NotEqual(HttpStatusCode.OK, post.StatusCode);
        }
        using (var nonOwner = host.Client(IsolatedSaasHost.PlatformHost))
        {
            await IsolatedSaasHost.AssertPlatformLoginRejectedAsync(nonOwner, a.Email);
            using var denied = await nonOwner.GetAsync(ReleasesPage);
            Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
            Assert.Equal("/Platform/Login", denied.Headers.Location!.AbsolutePath);
        }
        using (var hotelOwner = host.Client(a.Host))
        {
            await IsolatedSaasHost.LoginAsync(hotelOwner, a.Email);
            Assert.Equal(HttpStatusCode.NotFound, (await hotelOwner.GetAsync(ReleasesPage)).StatusCode);
            Assert.DoesNotContain("Yayınlar", System.Net.WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(hotelOwner, "/Admin/Dashboard")));
        }
        using (var passwordOnly = host.Client(IsolatedSaasHost.PlatformHost, await PasswordOnlyPlatformCookieAsync(host)))
        {
            Assert.Equal(HttpStatusCode.Redirect, (await passwordOnly.GetAsync(ReleasesPage)).StatusCode);
            using var post = await passwordOnly.PostAsync(Approve(NewSha), new FormUrlEncodedContent(new Dictionary<string, string> { ["confirm"] = "yes" }));
            Assert.NotEqual(HttpStatusCode.OK, post.StatusCode);
        }
        Assert.Equal(ReleaseCandidateStatus.Available, await StatusAsync(host, NewSha));

        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        Assert.Contains("href=\"/Platform/Releases\"", await IsolatedSaasHost.PageAsync(platform, "/Platform"));
        var page = System.Net.WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, ReleasesPage));
        Assert.Contains("<h1>Yayınlar</h1>", page);
        Assert.Contains("<code id=\"release-live-commit\">aaaaaaa</code>", page);
        Assert.Contains("51 migration", page);
        Assert.Contains($"action=\"{Approve(NewSha)}\"", page);
        Assert.DoesNotContain($"action=\"{Approve(MigrationSha)}\"", page);
        Assert.DoesNotContain($"action=\"{Approve(FailingSha)}\"", page);
        Assert.DoesNotContain($"action=\"{Approve(LiveSha)}\"", page);
        Assert.Contains("Veritabanı değişikliği var — Manager kuracak.", page);
        Assert.Contains("Testlerin hepsi geçmedi; bu sürüm kurulamaz.", page);
        Assert.Contains($"id=\"rollback-{ids[OlderSha]}\"", page);
        Assert.DoesNotContain($"id=\"rollback-{ids[NewSha]}\"", page);
        Assert.True(page.IndexOf(FailingSha, StringComparison.Ordinal) < page.IndexOf(NewSha, StringComparison.Ordinal), "En yeni commit en üstte.");

        // Formu atlayan istekler de aynı kurallardan geçer.
        using (var noCsrf = await platform.PostAsync(Approve(NewSha), new FormUrlEncodedContent(new Dictionary<string, string> { ["confirm"] = "yes" })))
            Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        foreach (var (sha, form) in new[]
                 {
                     (NewSha, new Dictionary<string, string>()),
                     (MigrationSha, new Dictionary<string, string> { ["confirm"] = "yes" }),
                     (FailingSha, new Dictionary<string, string> { ["confirm"] = "yes" }),
                     (LiveSha, new Dictionary<string, string> { ["confirm"] = "yes" }),
                     (OlderSha, new Dictionary<string, string> { ["confirm"] = "yes" }),
                     (OlderSha, new Dictionary<string, string> { ["confirm"] = "yes", ["rollbackText"] = "evet" }),
                 })
        {
            using var refused = await IsolatedSaasHost.PostAsync(platform, ReleasesPage, Approve(sha), form);
            Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        }
        await using (var scope = host.Services.CreateAsyncScope())
            Assert.DoesNotContain(await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().ReleaseCandidates.ToListAsync(),
                r => ReleaseCandidateService.IsActive(r.Status));

        using (var approved = await IsolatedSaasHost.PostAsync(platform, ReleasesPage, Approve(NewSha), new() { ["confirm"] = "yes" }))
            Assert.Equal(HttpStatusCode.Redirect, approved.StatusCode);
        string ownerId;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            ownerId = (await db.Users.SingleAsync(u => u.Email == IsolatedSaasHost.PlatformEmail)).Id;
            var row = await db.ReleaseCandidates.SingleAsync(r => r.CommitSha == NewSha);
            Assert.Equal((ReleaseCandidateStatus.Approved, ownerId, IsolatedSaasHost.PlatformEmail, false),
                (row.Status, row.ApprovedByUserId, row.ApprovedByName, row.RollbackConfirmed));
            Assert.NotNull(row.ApprovedAtUtc);
        }
        page = System.Net.WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, ReleasesPage));
        Assert.Contains($"action=\"{ReleasesPage}/{ids[NewSha]}/Cancel\"", page);
        Assert.DoesNotContain($"action=\"{Approve(OlderSha)}\"", page);
        Assert.Contains("Başka bir sürüm onaylı ya da kuruluyor; önce o bitmeli.", page);
        Assert.Contains("<div class=\"value\" id=\"release-active\">bbbbbbb · Onaylandı</div>", page);

        // Tek etkin kurulum: ikinci onay reddedilir, geri alınan onaydan sonra eski sürüme dönüş yazıyla onaylanır.
        using (var second = await IsolatedSaasHost.PostAsync(platform, ReleasesPage, Approve(OlderSha),
                   new() { ["confirm"] = "yes", ["rollbackText"] = ReleaseCandidateService.RollbackPhrase }))
            Assert.Equal(HttpStatusCode.Redirect, second.StatusCode);
        Assert.Equal(ReleaseCandidateStatus.Superseded, await StatusAsync(host, OlderSha));
        using (var cancel = await IsolatedSaasHost.PostAsync(platform, ReleasesPage, $"{ReleasesPage}/{ids[NewSha]}/Cancel", new()))
            Assert.Equal(HttpStatusCode.Redirect, cancel.StatusCode);
        Assert.Equal(ReleaseCandidateStatus.Available, await StatusAsync(host, NewSha));
        using (var rollback = await IsolatedSaasHost.PostAsync(platform, ReleasesPage, Approve(OlderSha),
                   new() { ["confirm"] = "yes", ["rollbackText"] = "  ESKİ SÜRÜME DÖN " }))
            Assert.Equal(HttpStatusCode.Redirect, rollback.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var older = await db.ReleaseCandidates.SingleAsync(r => r.CommitSha == OlderSha);
            Assert.Equal((ReleaseCandidateStatus.Approved, true, ownerId), (older.Status, older.RollbackConfirmed, older.ApprovedByUserId));
            Assert.Equal("Onay geri alındı (platform@example.test).", (await db.ReleaseCandidates.SingleAsync(r => r.CommitSha == NewSha)).ResultMessage);
            // Ajan kuruluma başladı: onay artık geri alınamaz ve yenisi verilemez.
            await db.ReleaseCandidates.Where(r => r.CommitSha == OlderSha)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ReleaseCandidateStatus.Installing));
        }
        using (var late = await IsolatedSaasHost.PostAsync(platform, ReleasesPage, $"{ReleasesPage}/{ids[OlderSha]}/Cancel", new()))
            Assert.Equal(HttpStatusCode.Redirect, late.StatusCode);
        using (var during = await IsolatedSaasHost.PostAsync(platform, ReleasesPage, Approve(NewSha), new() { ["confirm"] = "yes" }))
            Assert.Equal(HttpStatusCode.Redirect, during.StatusCode);
        Assert.Equal(ReleaseCandidateStatus.Installing, await StatusAsync(host, OlderSha));
        Assert.Equal(ReleaseCandidateStatus.Available, await StatusAsync(host, NewSha));
        using (var missing = await IsolatedSaasHost.PostAsync(platform, ReleasesPage, $"{ReleasesPage}/{Guid.NewGuid()}/Approve", new() { ["confirm"] = "yes" }))
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        // Son savunma hattı: veritabanı da ikinci "Approved" satırını kabul etmez.
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.ReleaseCandidates.Where(r => r.CommitSha == OlderSha).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ReleaseCandidateStatus.Approved));
            await Assert.ThrowsAnyAsync<Exception>(() => db.ReleaseCandidates.Where(r => r.CommitSha == NewSha).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, ReleaseCandidateStatus.Approved).SetProperty(r => r.ApprovedByUserId, "x")
                .SetProperty(r => r.ApprovedAtUtc, DateTime.UtcNow)));
        }
    }

    // 16.11.2026: bakım yedeği gece yedeğiyle çakıştı, satır Failed kaldı ve ekranda yeniden deneme yolu yoktu.
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task OnlyAFailureBeforeTheSwitchGetsTheRetryButtonAndItsApprovalIsAuditedLikeAnyOther()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true,
            configureServices: s => s.AddSingleton(new ReleaseIdentity(LiveSha)));
        const string backupFailed = "Bakım yedeği alınamadı; kurulum yapılmadı, canlı sürüm değişmedi.";
        string RetrySha = new('1', 40), AfterSwitchSha = new('2', 40), RolledBackSha = new('3', 40), StaleSha = new('4', 40);
        Dictionary<string, Guid> ids;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var schema = (await scope.ServiceProvider.GetRequiredService<ReleaseCandidateService>().ReadSchemaAsync())!;
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var now = DateTime.UtcNow;
            ReleaseCandidate Row(string sha, DateTime committed, ReleaseCandidateStatus status, string? message, bool started = true) => new()
            {
                CommitSha = sha, CommitMessage = "Sürüm " + sha[..1], CommittedAtUtc = committed, TestsPassed = 5, TestsTotal = 5,
                MigrationCount = schema.Count, LastMigration = schema.Last, ArtifactName = "iva-release-" + sha, GitHubRunId = 1,
                DiscoveredAtUtc = now, Status = status, ResultMessage = message, UpdatedAtUtc = now,
                ApprovedByUserId = status == ReleaseCandidateStatus.Installed ? null : "earlier-owner", ApprovedAtUtc = now.AddMinutes(-20),
                StartedAtUtc = started ? now.AddMinutes(-15) : null, FinishedAtUtc = now.AddMinutes(-14)
            };
            var rows = new[]
            {
                Row(LiveSha, now.AddHours(-5), ReleaseCandidateStatus.Installed, null),
                Row(RetrySha, now.AddHours(-1), ReleaseCandidateStatus.Failed, backupFailed),
                Row(AfterSwitchSha, now.AddHours(-2), ReleaseCandidateStatus.Failed,
                    "Yeni sürüm açılmadı ve önceki sürüme (aaaaaaa-20261115) dönüş de sağlıklı değil — Manager hemen kontrol etmeli!"),
                Row(RolledBackSha, now.AddHours(-3), ReleaseCandidateStatus.RolledBack,
                    "Yeni sürüm 90 sn içinde sağlıklı açılmadı; önceki sürüme (aaaaaaa-20261115) dönüldü, site çalışıyor."),
                Row(StaleSha, now.AddHours(-4), ReleaseCandidateStatus.Failed,
                    "Ajan kurulum sırasında kesildi; sürüm ve servis durumu Manager tarafından kontrol edilmeli."),
            };
            db.ReleaseCandidates.AddRange(rows);
            await db.SaveChangesAsync();
            ids = rows.ToDictionary(r => r.CommitSha, r => r.Id);
        }
        string Approve(string sha) => $"{ReleasesPage}/{ids[sha]}/Approve";
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        var page = System.Net.WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, ReleasesPage));
        Assert.Contains($"action=\"{Approve(RetrySha)}\"", page);
        Assert.Contains($"id=\"release-retry-{ids[RetrySha]}\"", page);
        Assert.Contains("Yeniden dene</button>", page);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(page, "Yeniden dene</button>"));
        Assert.Contains(backupFailed, page);   // ajanın sonuç mesajı görünür kalır
        foreach (var sha in new[] { AfterSwitchSha, RolledBackSha, StaleSha, LiveSha })
            Assert.DoesNotContain($"action=\"{Approve(sha)}\"", page);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(page, "yeniden denenemez — Manager kontrol etmeli").Count);

        foreach (var sha in new[] { AfterSwitchSha, RolledBackSha, StaleSha })
        {
            using var refused = await IsolatedSaasHost.PostAsync(platform, ReleasesPage, Approve(sha), new() { ["confirm"] = "yes" });
            Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        }
        Assert.Equal(ReleaseCandidateStatus.Failed, await StatusAsync(host, AfterSwitchSha));
        Assert.Equal(ReleaseCandidateStatus.RolledBack, await StatusAsync(host, RolledBackSha));
        Assert.Equal(ReleaseCandidateStatus.Failed, await StatusAsync(host, StaleSha));

        using (var retried = await IsolatedSaasHost.PostAsync(platform, ReleasesPage, Approve(RetrySha), new() { ["confirm"] = "yes" }))
            Assert.Equal(HttpStatusCode.Redirect, retried.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var ownerId = (await db.Users.SingleAsync(u => u.Email == IsolatedSaasHost.PlatformEmail)).Id;
            var row = await db.ReleaseCandidates.SingleAsync(r => r.CommitSha == RetrySha);
            Assert.Equal((ReleaseCandidateStatus.Approved, ownerId, IsolatedSaasHost.PlatformEmail, false),
                (row.Status, row.ApprovedByUserId, row.ApprovedByName, row.RollbackConfirmed));
            Assert.True(row.ApprovedAtUtc > DateTime.UtcNow.AddMinutes(-5), "Onay zamanı yeni denemenin zamanı.");
            Assert.Null(row.ResultMessage);
            Assert.Null(row.StartedAtUtc);
            Assert.Null(row.FinishedAtUtc);
        }
        page = System.Net.WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, ReleasesPage));
        Assert.Contains($"action=\"{ReleasesPage}/{ids[RetrySha]}/Cancel\"", page);
        Assert.DoesNotContain("Yeniden dene</button>", page);
        Assert.Contains("<div class=\"value\" id=\"release-active\">1111111 · Onaylandı</div>", page);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ConcurrentReleaseApprovalsLeaveExactlyOneActiveCandidate()
    {
        await using var host = await IsolatedSaasHost.StartAsync(configureServices: s => s.AddSingleton(new ReleaseIdentity(LiveSha)));
        var shas = Enumerable.Range(0, 6).Select(i => ((char)('0' + i)).ToString().PadRight(40, 'f')).ToArray();
        Guid[] ids;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<ReleaseCandidateService>();
            var schema = (await service.ReadSchemaAsync())!;
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var rows = shas.Select((sha, i) => new ReleaseCandidate
            {
                CommitSha = sha, CommitMessage = "Paralel " + i, CommittedAtUtc = DateTime.UtcNow.AddMinutes(i), TestsPassed = 3, TestsTotal = 3,
                MigrationCount = schema.Count, LastMigration = schema.Last, ArtifactName = "iva-release-" + sha, DiscoveredAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            }).ToList();
            db.ReleaseCandidates.AddRange(rows);
            await db.SaveChangesAsync();
            ids = rows.Select(r => r.Id).ToArray();
        }
        var results = await Task.WhenAll(ids.Select(async id =>
        {
            await using var scope = host.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<ReleaseCandidateService>()
                .ApproveAsync(id, LiveSha, "synthetic-owner", "platform@example.test", null);
        }));
        Assert.Single(results, r => r.Outcome == ReleaseApprovalOutcome.Approved);
        Assert.All(results.Where(r => r.Outcome != ReleaseApprovalOutcome.Approved), r => Assert.Equal(ReleaseApprovalOutcome.NotAllowed, r.Outcome));
        await using (var scope = host.Services.CreateAsyncScope())
            Assert.Single(await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().ReleaseCandidates
                .Where(r => r.Status == ReleaseCandidateStatus.Approved).ToListAsync());
    }

    private static async Task<ReleaseCandidateStatus> StatusAsync(IsolatedSaasHost host, string sha)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().ReleaseCandidates.SingleAsync(r => r.CommitSha == sha)).Status;
    }

    // Parolası doğru, imzası geçerli ama MFA kanıtı olmayan platform sahibi oturumu (PlatformMfaHttpTests ile aynı yöntem).
    private static async Task<CookieContainer> PasswordOnlyPlatformCookieAsync(IsolatedSaasHost host)
    {
        var jar = new CookieContainer();
        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = (await users.FindByEmailAsync(IsolatedSaasHost.PlatformEmail))!;
        scope.ServiceProvider.GetRequiredService<WebHost::IVA.HotelManagement.Web.Tenancy.TenantRequest>().MarkPlatform();
        var principal = await scope.ServiceProvider.GetRequiredService<IUserClaimsPrincipalFactory<ApplicationUser>>().CreateAsync(user);
        Assert.False(principal.HasClaim("amr", "mfa"));
        var options = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
        var ticket = new AuthenticationTicket(principal, new AuthenticationProperties
            { IssuedUtc = DateTimeOffset.UtcNow, ExpiresUtc = DateTimeOffset.UtcNow.AddHours(1) }, IdentityConstants.ApplicationScheme);
        jar.Add(new Uri($"http://{IsolatedSaasHost.PlatformHost}:{host.Port}"), new Cookie(options.Cookie.Name!, options.TicketDataFormat.Protect(ticket), "/"));
        return jar;
    }
}

public sealed class ReleaseCandidateRulesTests
{
    private static readonly ReleaseSchema Schema = new(49, "20261108145530_AddReleaseCandidates");

    private static ReleaseCandidate Candidate(string sha = "1111111111111111111111111111111111111111", int passed = 10, int total = 10,
        bool migrations = false, int? count = null, string? last = "20261108145530_AddReleaseCandidates", DateTime? committed = null,
        ReleaseCandidateStatus status = ReleaseCandidateStatus.Available) => new()
    {
        CommitSha = sha, TestsPassed = passed, TestsTotal = total, HasNewMigrations = migrations, MigrationCount = count ?? 49,
        LastMigration = last, CommittedAtUtc = committed ?? new DateTime(2026, 11, 8, 12, 0, 0), Status = status
    };

    [Fact]
    public void OnlyAFullyTestedSameSchemaNewerCandidateGetsTheInstallButton()
    {
        var live = Candidate("2222222222222222222222222222222222222222", committed: new DateTime(2026, 11, 7), status: ReleaseCandidateStatus.Installed);
        Assert.Equal(new ReleaseDecision(true, false, null), ReleaseCandidateService.Decide(Candidate(), live.CommitSha, live, Schema, false));
        Assert.Equal("Testlerin hepsi geçmedi; bu sürüm kurulamaz.", ReleaseCandidateService.Decide(Candidate(passed: 9), live.CommitSha, live, Schema, false).Reason);
        Assert.False(ReleaseCandidateService.Decide(Candidate(passed: 0, total: 0), live.CommitSha, live, Schema, false).CanInstall);
        Assert.Equal("Veritabanı değişikliği var — Manager kuracak.",
            ReleaseCandidateService.Decide(Candidate(migrations: true, count: 50), live.CommitSha, live, Schema, false).Reason);
        Assert.Equal("Veritabanı şeması canlıdan farklı — Manager kuracak.",
            ReleaseCandidateService.Decide(Candidate(count: 48, last: "20261107105334_AddRatePlanBoardType"), live.CommitSha, live, Schema, false).Reason);
        Assert.Equal("Canlı veritabanı şeması okunamadı.", ReleaseCandidateService.Decide(Candidate(), live.CommitSha, live, null, false).Reason);
        Assert.Equal("Bu sürüm zaten canlıda.", ReleaseCandidateService.Decide(Candidate(live.CommitSha), live.CommitSha, live, Schema, false).Reason);
        Assert.Equal("Başka bir sürüm onaylı ya da kuruluyor; önce o bitmeli.", ReleaseCandidateService.Decide(Candidate(), live.CommitSha, live, Schema, true).Reason);
        foreach (var status in Enum.GetValues<ReleaseCandidateStatus>().Where(s => s is not (ReleaseCandidateStatus.Available or ReleaseCandidateStatus.Superseded)))
        {
            var row = Candidate(status: status);
            row.StartedAtUtc = new DateTime(2026, 11, 8, 12, 5, 0);
            row.ResultMessage = "Beklenmeyen hata (OSError); Manager kontrol etmeli.";
            Assert.False(ReleaseCandidateService.Decide(row, live.CommitSha, live, Schema, false).CanInstall);
        }
        // Daha yeni sürüm kurulduğu için geride kalan satır, eski sürüme dönüş yazısıyla yeniden kurulabilir.
        var superseded = ReleaseCandidateService.Decide(Candidate(committed: new DateTime(2026, 11, 1), status: ReleaseCandidateStatus.Superseded),
            live.CommitSha, live, Schema, false);
        Assert.Equal((true, true), (superseded.CanInstall, superseded.RequiresRollbackConfirmation));
        var older = ReleaseCandidateService.Decide(Candidate(committed: new DateTime(2026, 11, 1)), live.CommitSha, live, Schema, false);
        Assert.Equal((true, true), (older.CanInstall, older.RequiresRollbackConfirmation));
        // Canlı commit tabloda yoksa dayanak en son kurulan satırdır; o da yoksa eski/yeni ayrımı yapılamaz.
        Assert.False(ReleaseCandidateService.Decide(Candidate(committed: new DateTime(2026, 11, 1)), null, null, Schema, false).RequiresRollbackConfirmation);
        Assert.Same(live, ReleaseCandidateService.Reference([Candidate(), live], "3333333333333333333333333333333333333333"));
    }

    private static ReleaseCandidate Failed(string? message, bool started = true, ReleaseCandidateStatus status = ReleaseCandidateStatus.Failed,
        int passed = 10, bool migrations = false, int? count = null, string? last = "20261108145530_AddReleaseCandidates",
        DateTime? committed = null, string sha = "1111111111111111111111111111111111111111")
    {
        var row = Candidate(sha, passed: passed, migrations: migrations, count: count, last: last, committed: committed, status: status);
        row.ResultMessage = message;
        row.StartedAtUtc = started ? new DateTime(2026, 11, 16, 0, 15, 30) : null;
        return row;
    }

    [Theory]
    // 16.11.2026 olayı: bakım yedeği gece yedeğiyle çakıştı (eski ajanın mesajı, satır kuruluma alınmıştı).
    [InlineData("Bakım yedeği alınamadı; kurulum yapılmadı, canlı sürüm değişmedi.", true, true)]
    [InlineData("Bakım yedeği alınamadı: gece yedeği aynı anda başladı; kurulum yapılmadı, canlı sürüm değişmedi.", true, true)]
    [InlineData("Yeni sürümde ön kontrol başarısız: keyring; geçiş yapılmadı, canlı sürüm değişmedi.", true, true)]
    [InlineData("Beklenmeyen hata (PermissionError); Manager kontrol etmeli; canlı sürüm değişmedi.  ", true, true)]
    // Kuruluma hiç alınmamış (indirme/doğrulama sırasında durmuş) satır: eski ajanın mesajında işaret olmasa da güvenli.
    [InlineData("Paket arşivinin özeti sürüm dizinindekiyle uyuşmuyor; kurulum yapılmadı.", false, true)]
    [InlineData(null, false, true)]
    // Geçişten sonra ya da durumu bilinmeyen hatalar yeniden denenmez.
    [InlineData("Yeni sürüm açılmadı ve önceki sürüme (2d2974b-20261115) dönüş de sağlıklı değil — Manager hemen kontrol etmeli!", true, false)]
    [InlineData("Ajan kurulum sırasında kesildi; sürüm ve servis durumu Manager tarafından kontrol edilmeli.", true, false)]
    [InlineData("Beklenmeyen hata (OSError); Manager kontrol etmeli.", true, false)]
    [InlineData("canlı sürüm değişmedi mi, Manager kontrol etmeli.", true, false)]
    [InlineData("Bakım yedeği alınamadı; kurulum yapılmadı, CANLI SÜRÜM DEĞİŞMEDİ.", true, false)]
    [InlineData(null, true, false)]
    public void OnlyAFailureBeforeTheSwitchIsRetryable(string? message, bool started, bool retryable)
    {
        var live = Candidate("2222222222222222222222222222222222222222", committed: new DateTime(2026, 11, 7), status: ReleaseCandidateStatus.Installed);
        var row = Failed(message, started);
        Assert.Equal(retryable, ReleaseCandidateService.IsRetryable(row));
        var decision = ReleaseCandidateService.Decide(row, live.CommitSha, live, Schema, false);
        Assert.Equal((retryable, retryable, false), (decision.CanInstall, decision.IsRetry, decision.RequiresRollbackConfirmation));
        if (!retryable)
            Assert.Equal("Kurulum canlı sürüm değiştikten sonra durdu ya da durumu bilinmiyor; yeniden denenemez — Manager kontrol etmeli.", decision.Reason);
    }

    [Fact]
    public void RolledBackRejectedAndOtherStatusesNeverRetryEvenWithTheMarker()
    {
        const string marker = "Bakım yedeği alınamadı; kurulum yapılmadı, canlı sürüm değişmedi.";
        var live = Candidate("2222222222222222222222222222222222222222", committed: new DateTime(2026, 11, 7), status: ReleaseCandidateStatus.Installed);
        foreach (var status in Enum.GetValues<ReleaseCandidateStatus>().Where(s => s != ReleaseCandidateStatus.Failed))
            foreach (var started in new[] { true, false })
            {
                var row = Failed(marker, started, status);
                Assert.False(ReleaseCandidateService.IsRetryable(row), status.ToString());
                var decision = ReleaseCandidateService.Decide(row, live.CommitSha, live, Schema, false);
                Assert.False(decision.IsRetry, status.ToString());
                Assert.Equal(status is ReleaseCandidateStatus.Available or ReleaseCandidateStatus.Superseded, decision.CanInstall);
            }
    }

    [Fact]
    public void ARetryStillPassesEveryInstallGuard()
    {
        const string marker = "Bakım yedeği alınamadı; kurulum yapılmadı, canlı sürüm değişmedi.";
        var live = Candidate("2222222222222222222222222222222222222222", committed: new DateTime(2026, 11, 7), status: ReleaseCandidateStatus.Installed);
        ReleaseDecision Decide(ReleaseCandidate row, bool anotherActive = false, ReleaseSchema? schema = null)
            => ReleaseCandidateService.Decide(row, live.CommitSha, live, schema ?? Schema, anotherActive);
        Assert.Equal(new ReleaseDecision(true, false, null, true), Decide(Failed(marker)));
        Assert.Equal("Testlerin hepsi geçmedi; bu sürüm kurulamaz.", Decide(Failed(marker, passed: 9)).Reason);
        Assert.Equal("Veritabanı değişikliği var — Manager kuracak.", Decide(Failed(marker, migrations: true, count: 50)).Reason);
        Assert.Equal("Veritabanı şeması canlıdan farklı — Manager kuracak.",
            Decide(Failed(marker, count: 48, last: "20261107105334_AddRatePlanBoardType")).Reason);
        Assert.Equal("Canlı veritabanı şeması okunamadı.", ReleaseCandidateService.Decide(Failed(marker), live.CommitSha, live, null, false).Reason);
        Assert.Equal("Bu sürüm zaten canlıda.", Decide(Failed(marker, sha: live.CommitSha)).Reason);
        Assert.Equal("Başka bir sürüm onaylı ya da kuruluyor; önce o bitmeli.", Decide(Failed(marker), anotherActive: true).Reason);
        Assert.All(new[] { Decide(Failed(marker, passed: 9)), Decide(Failed(marker), anotherActive: true) }, d => Assert.False(d.CanInstall));
        // Canlıdan eski commit'in yeniden denemesi de "eski sürüme dön" yazısı ister.
        var older = Decide(Failed(marker, committed: new DateTime(2026, 11, 1)));
        Assert.Equal((true, true, true), (older.CanInstall, older.RequiresRollbackConfirmation, older.IsRetry));
    }


    [Theory]
    [InlineData("eski sürüme dön", true)]
    [InlineData("  ESKİ SÜRÜME DÖN ", true)]
    [InlineData("Eski Sürüme Dön", true)]
    [InlineData("eski surume don", false)]
    [InlineData("evet", false)]
    [InlineData(null, false)]
    public void RollbackNeedsTheExactPhrase(string? text, bool accepted) => Assert.Equal(accepted, ReleaseCandidateService.RollbackTextMatches(text));

    [Theory]
    [InlineData("1.0.0+7decfa5ce2b68ec71aedd26fdedffadf18cba69e", "7decfa5ce2b68ec71aedd26fdedffadf18cba69e")]
    [InlineData("1.0.0", null)]
    [InlineData("1.0.0+7decfa5", null)]
    [InlineData("1.0.0+7DECFA5CE2B68EC71AEDD26FDEDFFADF18CBA69E", null)]
    public void LiveCommitComesFromTheInformationalVersion(string version, string? commit)
        => Assert.Equal(commit, ReleaseIdentity.FromInformationalVersion(version).Commit);
}
