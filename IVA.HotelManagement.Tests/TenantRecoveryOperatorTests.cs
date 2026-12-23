extern alias WebHost;

using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Recovery;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using Operator = WebHost::IVA.HotelManagement.Web.Services.TenantRecoveryOperator;
using OperatorCase = WebHost::IVA.HotelManagement.Web.Services.TenantRecoveryOperatorCase;
using OperatorOptions = WebHost::IVA.HotelManagement.Web.Services.TenantRecoveryOperatorOptions;
using OwnerAuthorization = WebHost::IVA.HotelManagement.Web.Platform.PlatformAuthorization;
using OwnerOptions = WebHost::IVA.HotelManagement.Web.Platform.PlatformOptions;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantRecoveryExportTests
{
    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("interrupted")]
    [InlineData("retry-pending")]
    [InlineData("retry-archive")]
    [InlineData("retry-restored")]
    [InlineData("finalized")]
    public async Task OperatorHttpInspectsOnlyConfiguredRehearsalAndPreservesDataKeysFilesAndHistory(string scenario)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var selected = await OperatorCaseFor(package, target);
        if (scenario is "interrupted" or "finalized")
        {
            await using var context = target.Context(source.A, new InterruptCommit(false));
            await Error("RESTORE_RECONCILIATION_REQUIRED", () => RunInterruptedRestore(exporter, package, target, context));
            if (scenario == "finalized") selected.EvidenceId = (await FinalizeRestore(exporter, package, target)).ArchiveId;
        }
        else
        {
            await InterruptForRetry(exporter, package, target, false);
            if (scenario == "retry-pending")
            {
                await Error("RESTORE_RETRY_PREPARATION_FAILED", () => PrepareRetry(exporter, package, target,
                    new RetryAction(phase => { if (phase == TenantRecoveryRetryPhase.FilesQuarantined) throw new IOException("synthetic interruption"); })));
                selected.EvidenceId = "restore-" + source.A.ToString("N");
            }
            else
            {
                selected.EvidenceId = (await PrepareRetry(exporter, package, target)).ArchiveId;
                if (scenario == "retry-restored") await Restore(exporter, package, target);
            }
        }
        await using var host = await OperatorHost(selected);
        using var client = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(client, IsolatedSaasHost.PlatformEmail);
        var before = await EvidenceDigests(source, target);
        var rootFiles = FilesDigest(target.Root);
        var hostData = await OperatorHostDigest(host);
        using var response = await IsolatedSaasHost.PostAsync(client, "/Platform/Recovery", "/Platform/Recovery/Inspect", new()
        {
            ["caseId"] = selected.Id, ["offlineCopyAcknowledged"] = "true",
            // These unsupported fields must never select another target, tenant or file.
            ["ConnectionString"] = "SYNTHETIC-PRIVATE-UNTRUSTED", ["TenantId"] = target.B.ToString(),
            ["PackagePath"] = source.Root, ["EvidenceId"] = "../../other"
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains("data-check=\"tables\">57", html);
        Assert.DoesNotContain("SYNTHETIC-PRIVATE-UNTRUSTED", html);
        Assert.DoesNotContain(target.Root, html); Assert.DoesNotContain(selected.ConnectionString, html);
        Assert.DoesNotContain(await source.Db.Reservations.Select(r => r.GuestName).FirstAsync(), html);
        var matches = scenario is "interrupted" or "finalized" or "retry-restored";
        Assert.Contains("data-check=\"data-match\">" + (matches ? "Evet" : "Hayır"), html);
        Assert.Contains("data-check=\"data-empty\">" + (matches ? "Hayır" : "Evet"), html);
        Assert.Equal(before, await EvidenceDigests(source, target));
        Assert.Equal(rootFiles, FilesDigest(target.Root));
        Assert.Equal(hostData, await OperatorHostDigest(host));
        if (scenario == "retry-pending") await Error("RESTORE_JOURNAL_INCOMPLETE", () => PrepareRetry(exporter, package, target));
        if (scenario == "retry-restored")
        {
            await target.Db.Database.ExecuteSqlRawAsync("UPDATE \"Rooms\" SET \"Name\"='SYNTHETIC-PRIVATE-CHANGED' WHERE \"TenantId\"={0}", source.A);
            var changed = await EvidenceDigests(source, target);
            using var fresh = await IsolatedSaasHost.PostAsync(client, "/Platform/Recovery", "/Platform/Recovery/Inspect",
                new() { ["caseId"] = selected.Id, ["offlineCopyAcknowledged"] = "true" });
            Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
            var currentHtml = WebUtility.HtmlDecode(await fresh.Content.ReadAsStringAsync());
            Assert.Contains("Manuel inceleme gerekli", currentHtml);
            Assert.Contains("data-check=\"data-match\">Hayır", currentHtml);
            Assert.DoesNotContain("SYNTHETIC-PRIVATE-CHANGED", currentHtml);
            Assert.Equal(changed, await EvidenceDigests(source, target));
            Assert.Equal(hostData, await OperatorHostDigest(host));
        }
        var folder = Path.Combine(FindRepo(), "tmp", "saas-readiness", "tenant-operator"); Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, scenario + ".json"), JsonSerializer.Serialize(new
        {
            format = "iva-tenant-recovery-operator-http-v1", measuredAtUtc = DateTime.UtcNow, scenario,
            syntheticDataOnly = true, realCookiesMvcAntiforgery = true, authenticatedPlatformOwner = true,
            inspectionHttp = 200, noStore = true, businessTables = 57, businessRows = 17, files = 2,
            serverAllowlistUsedInsteadOfSubmittedPaths = true, sourceTargetIdentitySequencesFilesKeysAndHostDatabaseUnchanged = true,
            secretsPathsAndGuestDataAbsentFromResponse = true, historySeparatedFromCurrentResult = true,
            laterMismatchRevalidated = scenario == "retry-restored", automaticResumeImplemented = false,
            productionAccepted = false, crashRecoveryAccepted = false
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OperatorHttpRequiresPlatformHostOwnerCookieAntiforgeryAndExplicitEnablement(bool enabled)
    {
        var selected = new OperatorCase { Id = "unopened-target", ConnectionString = "SYNTHETIC-PRIVATE-NOT-TO-BE-OPENED" };
        await using var host = await OperatorHost(selected, enabled);
        using var anonymous = host.Client(IsolatedSaasHost.PlatformHost);
        using var challenge = await anonymous.GetAsync("/Platform/Recovery");
        Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
        using var owner = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(owner, IsolatedSaasHost.PlatformEmail);
        var before = await OperatorHostDigest(host);
        using var get = await owner.GetAsync("/Platform/Recovery");
        Assert.Equal(enabled ? HttpStatusCode.OK : HttpStatusCode.NotFound, get.StatusCode);
        if (enabled)
        {
            using var noToken = await owner.PostAsync("/Platform/Recovery/Inspect", new FormUrlEncodedContent(new Dictionary<string, string>
                { ["caseId"] = selected.Id, ["offlineCopyAcknowledged"] = "true" }));
            Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
            using var noOffline = await IsolatedSaasHost.PostAsync(owner, "/Platform/Recovery", "/Platform/Recovery/Inspect", new() { ["caseId"] = selected.Id });
            Assert.Equal(HttpStatusCode.BadRequest, noOffline.StatusCode);
            Assert.Contains("OFFLINE_ACKNOWLEDGEMENT_REQUIRED", await noOffline.Content.ReadAsStringAsync());
            using var foreign = await IsolatedSaasHost.PostAsync(owner, "/Platform/Recovery", "/Platform/Recovery/Inspect",
                new() { ["caseId"] = "../unknown-private-target", ["offlineCopyAcknowledged"] = "true" });
            Assert.Equal(HttpStatusCode.BadRequest, foreign.StatusCode);
            var text = await foreign.Content.ReadAsStringAsync();
            Assert.Contains("RECOVERY_OPERATOR_CASE_NOT_FOUND", text); Assert.DoesNotContain("unknown-private-target", text);
        }
        Assert.Equal(before, await OperatorHostDigest(host));
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;
            var hotel = await sp.GetRequiredService<TenantOnboardingService>().CreateAsync("operator-denied", "Synthetic hotel",
                "hotel-owner@example.test", IsolatedSaasHost.Password, "Synthetic owner");
            var catalog = sp.GetRequiredService<TenantCatalogService>();
            var domain = await catalog.AddDomainAsync(hotel.Tenant.Id, "operator-denied.localhost");
            await catalog.VerifyDomainAsync(hotel.Tenant.Id, domain.Id); await catalog.SetActiveAsync(hotel.Tenant.Id, true);
            await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Tenant.Id);
            await sp.GetRequiredService<ISiteSettingService>().SetValueAsync("setup_completed", "true");
        }
        using var hotelOwner = host.Client("operator-denied.localhost");
        await IsolatedSaasHost.LoginAsync(hotelOwner, "hotel-owner@example.test");
        using var denied = await hotelOwner.GetAsync("/Platform/Recovery");
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
    }

    [Theory]
    [InlineData("anonymous", "RECOVERY_OPERATOR_FORBIDDEN")]
    [InlineData("tenant-owner", "RECOVERY_OPERATOR_FORBIDDEN")]
    [InlineData("disabled", "RECOVERY_OPERATOR_DISABLED")]
    [InlineData("offline", "OFFLINE_ACKNOWLEDGEMENT_REQUIRED")]
    [InlineData("unknown", "RECOVERY_OPERATOR_CASE_NOT_FOUND")]
    [InlineData("duplicate", "RECOVERY_OPERATOR_CONFIGURATION_INVALID")]
    [InlineData("remote", "RECOVERY_OPERATOR_TARGET_REJECTED")]
    [InlineData("demo", "RECOVERY_OPERATOR_TARGET_REJECTED")]
    [InlineData("normal", "RECOVERY_OPERATOR_TARGET_REJECTED")]
    [InlineData("malformed", "RECOVERY_OPERATOR_INSPECTION_FAILED")]
    [InlineData("oversized-id", "RECOVERY_OPERATOR_CASE_NOT_FOUND")]
    public async Task OperatorServiceDeniesUnauthorizedOrUnlistedTargetsBeforeAnyStorageOrDatabaseAccess(string scenario, string error)
    {
        var selected = new OperatorCase { Id = "prova-01", TenantId = Guid.NewGuid(),
            ConnectionString = "Host=localhost;Database=IVA_TenantRecovery_" + Guid.NewGuid().ToString("N"),
            PackagePath = "SYNTHETIC-PRIVATE-MUST-NOT-BE-OPENED" };
        var options = new OperatorOptions { Enabled = scenario != "disabled", Cases = [selected] };
        if (scenario == "duplicate") options.Cases.Add(selected);
        if (scenario == "remote") selected.ConnectionString = selected.ConnectionString.Replace("localhost", "remote.example.test");
        if (scenario == "demo") selected.ConnectionString = "Host=localhost;Database=IVA_SaaS_Demo";
        if (scenario == "normal") selected.ConnectionString = "Host=localhost;Database=postgres";
        if (scenario == "malformed") selected.ConnectionString = "SYNTHETIC-PRIVATE-INVALID-CONNECTION";
        var inspector = new Operator(Options.Create(options), new OwnerAuthorization(Options.Create(new OwnerOptions { Owners = [IsolatedSaasHost.PlatformEmail] })));
        var identity = new ClaimsIdentity([new Claim("amr", "mfa"), new Claim(ClaimTypes.Email, scenario == "tenant-owner" ? "tenant-owner@example.test" : IsolatedSaasHost.PlatformEmail),
            new Claim(ClaimTypes.Role, "Owner"), new Claim(ClaimTypes.Role, "Admin")], scenario == "anonymous" ? null : "Synthetic");
        var result = await inspector.InspectAsync(new(identity), scenario == "unknown" ? "other" : scenario == "oversized-id" ? new string('x', 10000) : selected.Id, scenario != "offline");
        Assert.Equal(error, result.ErrorCode); Assert.Null(result.Current); Assert.Null(result.Evidence);
        Assert.True(result.ReadOnly); Assert.False(result.AutomaticResumeAllowed || result.ProductionAccepted);
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("application", "PACKAGE_INVALID")]
    [InlineData("missing-keys", "RECOVERY_OPERATOR_STORAGE_REQUIRED")]
    [InlineData("truncated", "PACKAGE_INVALID")]
    [InlineData("key-oversized", "RECOVERY_OPERATOR_KEYRING_REQUIRED")]
    [InlineData("public-package", "RECOVERY_OPERATOR_STORAGE_NOT_PRIVATE")]
    [InlineData("active", "TARGET_NOT_QUARANTINED")]
    public async Task OperatorHttpFailsClosedWithoutLeakingPrivateInputsOrCreatingReplacementKeys(string scenario, string code)
    {
        await using var source = await CreateFixture();
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        await InterruptForRetry(exporter, package, target, false);
        var selected = await OperatorCaseFor(package, target);
        switch (scenario)
        {
            case "application": selected.KeyRingApplicationName = "SYNTHETIC-PRIVATE-WRONG-APPLICATION"; break;
            case "missing-keys": selected.KeyRingPath = Path.Combine(target.Root, "missing-keys"); break;
            case "truncated": await File.WriteAllTextAsync(selected.PackagePath, "SYNTHETIC-PRIVATE-BROKEN-PACKAGE"); break;
            case "key-oversized": await File.WriteAllBytesAsync(Path.Combine(selected.KeyRingPath, "key-oversized.xml"), new byte[262145]); break;
            case "public-package": selected.PackagePath = Path.Combine(target.Uploads, "public-package.bin"); await using (var file = File.Create(selected.PackagePath)) await package.WriteToAsync(file); break;
            case "active": await target.Db.Database.ExecuteSqlRawAsync("UPDATE \"Tenants\" SET \"IsActive\"=TRUE WHERE \"Id\"={0}", source.A); break;
        }
        await using var host = await OperatorHost(selected);
        using var client = host.Client(IsolatedSaasHost.PlatformHost); await IsolatedSaasHost.LoginAsync(client, IsolatedSaasHost.PlatformEmail);
        var before = await EvidenceDigests(source, target); var files = FilesDigest(target.Root); var hostData = await OperatorHostDigest(host);
        using var response = await IsolatedSaasHost.PostAsync(client, "/Platform/Recovery", "/Platform/Recovery/Inspect",
            new() { ["caseId"] = selected.Id, ["offlineCopyAcknowledged"] = "true" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var html = await response.Content.ReadAsStringAsync(); Assert.Contains(code, html);
        Assert.DoesNotContain(target.Root, html); Assert.DoesNotContain("SYNTHETIC-PRIVATE", html);
        Assert.DoesNotContain(selected.ConnectionString, html);
        Assert.Equal(before, await EvidenceDigests(source, target)); Assert.Equal(files, FilesDigest(target.Root));
        Assert.Equal(hostData, await OperatorHostDigest(host));
        Assert.False(Directory.Exists(Path.Combine(target.Root, "missing-keys")));
    }

    private static async Task<OperatorCase> OperatorCaseFor(TenantRecoveryPackage package, RestoreTarget target)
    {
        var path = Path.Combine(target.Root, "operator-package.bin");
        await using (var file = File.Create(path)) await package.WriteToAsync(file);
        return new() { Id = "prova-01", TenantId = target.A, ConnectionString = target.ConnectionString, PackagePath = path,
            UploadsRoot = target.Uploads, WorkRoot = target.Work, KeyRingPath = Path.Combine(target.Root, "keys"), KeyRingApplicationName = "IVA.RecoveryTests" };
    }

    private static Task<IsolatedSaasHost> OperatorHost(OperatorCase selected, bool enabled = true) =>
        IsolatedSaasHost.StartAsync(configureServices: services => services.Configure<OperatorOptions>(o => { o.Enabled = enabled; o.Cases = [selected]; }));

    private static async Task<string> OperatorHostDigest(IsolatedSaasHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString()); await connection.OpenAsync();
        var tables = new List<string>();
        await using (var command = new NpgsqlCommand("SELECT tablename FROM pg_tables WHERE schemaname='public' ORDER BY tablename COLLATE \"C\"", connection))
        await using (var reader = await command.ExecuteReaderAsync()) while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
        var rows = new StringBuilder();
        foreach (var table in tables)
        {
            rows.Append(table).Append('\n');
            await using var command = new NpgsqlCommand($"SELECT row_to_json(t)::text FROM public.\"{table.Replace("\"", "\"\"")}\" t ORDER BY row_to_json(t)::text COLLATE \"C\"", connection);
            await using var reader = await command.ExecuteReaderAsync(); while (await reader.ReadAsync()) rows.Append(reader.GetString(0)).Append('\n');
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rows.ToString())));
    }
}
