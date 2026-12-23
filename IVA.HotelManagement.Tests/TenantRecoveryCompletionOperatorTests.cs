extern alias WebHost;

using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Services.Recovery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;
using Operator = WebHost::IVA.HotelManagement.Web.Services.TenantRecoveryOperator;
using OperatorCase = WebHost::IVA.HotelManagement.Web.Services.TenantRecoveryOperatorCase;
using OperatorOptions = WebHost::IVA.HotelManagement.Web.Services.TenantRecoveryOperatorOptions;
using OwnerAuthorization = WebHost::IVA.HotelManagement.Web.Platform.PlatformAuthorization;
using OwnerOptions = WebHost::IVA.HotelManagement.Web.Platform.PlatformOptions;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantRecoveryExportTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PendingFinalizationCompletionHttpRequiresReviewedOwnerApprovalAndPreservesOriginalEvidence()
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = await PendingCompletion(exporter, package, target);
        var selected = await CompletionCase(package, target);
        await using var host = await CompletionHost(selected);
        using var owner = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(owner, IsolatedSaasHost.PlatformEmail);
        var before = await EvidenceDigests(source, target); var hostData = await OperatorHostDigest(host);
        var original = FilesDigest(Path.GetDirectoryName(JournalPath(target))!);
        var approval = await CompletionApproval(owner, selected);
        Assert.Equal(before, await EvidenceDigests(source, target)); // issuing approval remains read-only
        // Another owner's approval must fail before any write attempt. The HTTP path below
        // independently exercises the real owner cookie and antiforgery boundary.
        using (var scope = host.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<Operator>();
            var rejected = await service.CompletePendingFinalizationAsync(new(new ClaimsIdentity([new Claim("amr", "mfa"),
                new Claim(ClaimTypes.Email, IsolatedSaasHost.PlatformEmail), new Claim(ClaimTypes.NameIdentifier, "synthetic-other-id")], "Synthetic")),
                selected.Id, approval, true, true);
            Assert.Equal("RECOVERY_OPERATOR_APPROVAL_INVALID", rejected.ErrorCode); Assert.True(rejected.ReadOnly);
        }
        using var response = await IsolatedSaasHost.PostAsync(owner, "/Platform/Recovery", "/Platform/Recovery/CompletePendingFinalization",
            CompletionFields(selected.Id, approval));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.True(response.Headers.CacheControl?.NoStore);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains("data-check=\"completion\">Yarım arşivleme tamamlandı", html);
        Assert.DoesNotContain("name=\"approvalToken\"", html);
        Assert.DoesNotContain(target.Root, html); Assert.DoesNotContain(selected.ConnectionString, html);
        Assert.DoesNotContain(await source.Db.Reservations.Select(r => r.GuestName).FirstAsync(), html);
        Assert.Equal(original, FilesDigest(Path.Combine(target.Work, reviewed.ArchiveId)));
        var after = await EvidenceDigests(source, target);
        for (var i = 0; i < before.Length; i++) if (i != 5) Assert.Equal(before[i], after[i]);
        using var replay = await IsolatedSaasHost.PostAsync(owner, "/Platform/Recovery", "/Platform/Recovery/CompletePendingFinalization",
            CompletionFields(selected.Id, approval));
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.Contains("RESTORE_JOURNAL_REQUIRED", await replay.Content.ReadAsStringAsync());
        Assert.Equal(TenantRecoveryEvidenceState.CompletedArchiveVerified, (await ReadEvidence(exporter, package, target, reviewed.ArchiveId)).State);
        await AssertRetriedContent(source, target, exporter, package);
        Assert.Equal(after, await EvidenceDigests(source, target)); Assert.Equal(hostData, await OperatorHostDigest(host));
        await CompletionSummary("http-owner", new
        {
            syntheticDataOnly = true, realCookiesMvcAntiforgery = true, authenticatedPlatformOwner = true,
            twoExplicitServerGates = true, ownerCaseAndEvidenceBoundApproval = true, approvalLifetimeMinutes = 10,
            inspectionReadOnly = true, completionHttp = 200, replayHttp = 400, noStore = true,
            businessTables = 57, businessRows = 17, files = 2,
            originalDecisionJournalReceiptAndTimePreserved = true, sourceTargetOtherTenantIdentitySequencesUploadsAndKeysUnchanged = true,
            panelDatabaseUnchanged = true, secretsPathsAndGuestDataAbsentFromResponse = true,
            reexportRowsFilesReservationLedgerPaymentAndRefundTotalsReconciled = true,
            automaticResumeImplemented = false, tenantActivated = false, productionAccepted = false
        });
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("missing", "RECOVERY_OPERATOR_APPROVAL_INVALID")]
    [InlineData("tamper", "RECOVERY_OPERATOR_APPROVAL_INVALID")]
    [InlineData("expired", "RECOVERY_OPERATOR_APPROVAL_INVALID")]
    [InlineData("other-owner", "RECOVERY_OPERATOR_APPROVAL_INVALID")]
    [InlineData("other-case", "RECOVERY_OPERATOR_APPROVAL_INVALID")]
    [InlineData("offline", "OFFLINE_ACKNOWLEDGEMENT_REQUIRED")]
    [InlineData("decision", "RESTORE_COMPLETION_ACKNOWLEDGEMENT_REQUIRED")]
    [InlineData("case-disabled", "RECOVERY_OPERATOR_COMPLETION_DISABLED")]
    [InlineData("feature-disabled", "")]
    [InlineData("csrf", "")]
    [InlineData("anonymous", "")]
    [InlineData("foreign-host", "")]
    [InlineData("receipt-changed", "RESTORE_COMPLETION_EVIDENCE_CHANGED")]
    [InlineData("row-changed", "RESTORE_COMPLETION_MATCH_REQUIRED")]
    [InlineData("file-changed", "RESTORE_COMPLETION_MATCH_REQUIRED")]
    public async Task PendingFinalizationCompletionHttpRejectsStaleTransferredOrUnconfirmedApprovalWithoutMutation(string scenario, string code)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        await PendingCompletion(exporter, package, target);
        var selected = await CompletionCase(package, target);
        await using var host = await CompletionHost(selected);
        using var owner = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(owner, IsolatedSaasHost.PlatformEmail);
        var approval = await CompletionApproval(owner, selected);
        using var otherOwner = host.Client(IsolatedSaasHost.PlatformHost);
        using var anonymous = host.Client(IsolatedSaasHost.PlatformHost);
        using var foreign = host.Client("unknown.localhost");
        switch (scenario)
        {
            case "missing": approval = ""; break;
            case "tamper": approval = "x" + approval; break;
            case "expired":
                await using (var scope = host.Services.CreateAsyncScope())
                {
                    var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                    var user = (await users.FindByEmailAsync(IsolatedSaasHost.PlatformEmail))!;
                    var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(user.Id)));
                    var protector = host.Services.GetRequiredService<IDataProtectionProvider>()
                        .CreateProtector("IVA.TenantRecovery.PendingFinalizationApproval.v1", selected.Id, hash);
                    var plain = JsonNode.Parse(protector.Unprotect(approval))!.AsObject();
                    plain["ExpiresAtUtc"] = DateTimeOffset.UtcNow.AddSeconds(-1).ToString("o");
                    approval = protector.Protect(plain.ToJsonString());
                }
                break;
            case "other-owner":
                await using (var scope = host.Services.CreateAsyncScope())
                {
                    var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                    Assert.True((await users.CreateAsync(new ApplicationUser { UserName = "other-platform@example.test", Email = "other-platform@example.test",
                        FullName = "Synthetic second platform", EmailConfirmed = true }, IsolatedSaasHost.Password)).Succeeded);
                }
                await IsolatedSaasHost.LoginAsync(otherOwner, "other-platform@example.test"); break;
            case "other-case": selected.Id = "prova-02"; break;
            case "case-disabled": selected.AllowPendingFinalizationCompletion = false; break;
            case "feature-disabled": host.Services.GetRequiredService<IOptions<OperatorOptions>>().Value.EnablePendingFinalizationCompletion = false; break;
            case "receipt-changed": await File.AppendAllTextAsync(Path.Combine(Path.GetDirectoryName(JournalPath(target))!, "finalization.json"), " "); break;
            case "row-changed": await target.Db.Database.ExecuteSqlRawAsync("UPDATE \"Rooms\" SET \"Name\"='SYNTHETIC-PRIVATE-CHANGED' WHERE \"TenantId\"={0}", source.A); break;
            case "file-changed": await File.AppendAllTextAsync(Directory.EnumerateFiles(target.TenantFiles, "*", SearchOption.AllDirectories).First(), "synthetic change"); break;
        }
        var before = await EvidenceDigests(source, target); var hostData = await OperatorHostDigest(host);
        var fields = CompletionFields(selected.Id, approval);
        if (scenario == "offline") fields.Remove("offlineCopyAcknowledged");
        if (scenario == "decision") fields.Remove("completionAcknowledged");
        var active = scenario == "other-owner" ? otherOwner : owner;
        using var response = scenario is "csrf" or "anonymous" or "foreign-host"
            ? await (scenario == "anonymous" ? anonymous : scenario == "foreign-host" ? foreign : owner)
                .PostAsync("/Platform/Recovery/CompletePendingFinalization", new FormUrlEncodedContent(fields))
            : await IsolatedSaasHost.PostAsync(active, "/Platform/Recovery", "/Platform/Recovery/CompletePendingFinalization", fields);
        Assert.Equal(scenario is "feature-disabled" or "foreign-host" ? HttpStatusCode.NotFound
            : scenario == "anonymous" ? HttpStatusCode.Redirect : HttpStatusCode.BadRequest, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        if (code.Length > 0) { Assert.Contains(code, html); Assert.True(response.Headers.CacheControl?.NoStore); }
        Assert.DoesNotContain(target.Root, html); Assert.DoesNotContain(selected.ConnectionString, html);
        Assert.DoesNotContain("SYNTHETIC-PRIVATE", html); Assert.DoesNotContain(approval.Length > 0 ? approval : "IMPOSSIBLE-APPROVAL-SENTINEL", html);
        Assert.Equal(before, await EvidenceDigests(source, target)); Assert.Equal(hostData, await OperatorHostDigest(host));
        if (scenario == "receipt-changed")
        {
            await using var scope = host.Services.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = (await users.FindByEmailAsync(IsolatedSaasHost.PlatformEmail))!;
            var service = scope.ServiceProvider.GetRequiredService<Operator>();
            var result = await service.CompletePendingFinalizationAsync(new(new ClaimsIdentity([new Claim("amr", "mfa"),
                new Claim(ClaimTypes.Email, IsolatedSaasHost.PlatformEmail), new Claim(ClaimTypes.NameIdentifier, user.Id)], "Synthetic")),
                selected.Id, approval, true, true);
            Assert.Equal("RESTORE_COMPLETION_EVIDENCE_CHANGED", result.ErrorCode); Assert.True(result.WriteAttempted); Assert.False(result.ReadOnly);
            Assert.Equal(before, await EvidenceDigests(source, target));
        }
    }

    [Theory]
    [InlineData("anonymous", "RECOVERY_OPERATOR_FORBIDDEN")]
    [InlineData("hotel-owner", "RECOVERY_OPERATOR_FORBIDDEN")]
    [InlineData("disabled", "RECOVERY_OPERATOR_DISABLED")]
    [InlineData("write-disabled", "RECOVERY_OPERATOR_COMPLETION_DISABLED")]
    [InlineData("unknown-case", "RECOVERY_OPERATOR_CASE_NOT_FOUND")]
    public async Task PendingFinalizationCompletionServiceAuthorizesBeforeOpeningAnyTarget(string scenario, string code)
    {
        var selected = new OperatorCase { Id = "prova-01", TenantId = Guid.NewGuid(), ConnectionString = "SYNTHETIC-PRIVATE-MUST-NOT-OPEN" };
        var options = new OperatorOptions { Enabled = scenario != "disabled", EnablePendingFinalizationCompletion = scenario != "write-disabled", Cases = [selected] };
        var service = new Operator(Options.Create(options), new OwnerAuthorization(Options.Create(new OwnerOptions { Owners = [IsolatedSaasHost.PlatformEmail] })));
        var identity = new ClaimsIdentity([new Claim("amr", "mfa"), new Claim(ClaimTypes.Email, scenario == "hotel-owner" ? "hotel-owner@example.test" : IsolatedSaasHost.PlatformEmail),
            new Claim(ClaimTypes.NameIdentifier, "synthetic-owner"), new Claim(ClaimTypes.Role, "Owner"), new Claim(ClaimTypes.Role, "Admin")], scenario == "anonymous" ? null : "Synthetic");
        var result = await service.CompletePendingFinalizationAsync(new(identity), scenario == "unknown-case" ? "unknown" : selected.Id, "bad", true, true);
        Assert.Equal(code, result.ErrorCode); Assert.Null(result.Completion); Assert.True(result.ReadOnly);
    }

    private static async Task<OperatorCase> CompletionCase(TenantRecoveryPackage package, RestoreTarget target)
    {
        var selected = await OperatorCaseFor(package, target);
        selected.EvidenceId = "restore-" + target.A.ToString("N"); selected.AllowPendingFinalizationCompletion = true;
        return selected;
    }

    private static Task<IsolatedSaasHost> CompletionHost(OperatorCase selected, Action<IServiceCollection>? configure = null) => IsolatedSaasHost.StartAsync(configureServices: services =>
    {
        var audit = Path.Combine(Path.GetDirectoryName(selected.UploadsRoot)!, "operator-audit");
        Directory.CreateDirectory(audit);
        services.Configure<OperatorOptions>(o => { o.Enabled = true; o.EnablePendingFinalizationCompletion = true; o.Cases = [selected]; o.AuditRoot = audit; });
        services.Configure<OwnerOptions>(o => o.Owners.Add("other-platform@example.test"));
        configure?.Invoke(services);
    });

    private static async Task<string> CompletionApproval(HttpClient owner, OperatorCase selected)
    {
        using var response = await IsolatedSaasHost.PostAsync(owner, "/Platform/Recovery", "/Platform/Recovery/Inspect",
            new() { ["caseId"] = selected.Id, ["offlineCopyAcknowledged"] = "true" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.True(response.Headers.CacheControl?.NoStore);
        var match = Regex.Match(await response.Content.ReadAsStringAsync(), "name=\"approvalToken\" value=\"([^\"]+)\"");
        Assert.True(match.Success, "A fresh pending-finalization approval was not rendered.");
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    private static Dictionary<string, string> CompletionFields(string id, string approval) => new()
    {
        ["caseId"] = id, ["approvalToken"] = approval, ["offlineCopyAcknowledged"] = "true", ["completionAcknowledged"] = "true",
        ["ConnectionString"] = "SYNTHETIC-PRIVATE-UNTRUSTED", ["TenantId"] = Guid.Empty.ToString(), ["EvidenceId"] = "../other"
    };
}
