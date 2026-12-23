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
using AuditInterface = WebHost::IVA.HotelManagement.Web.Services.ITenantRecoveryOperatorAudit;
using Audit = WebHost::IVA.HotelManagement.Web.Services.TenantRecoveryOperatorAudit;
using AuditAttempt = WebHost::IVA.HotelManagement.Web.Services.TenantRecoveryAuditAttempt;
using AuditRecord = WebHost::IVA.HotelManagement.Web.Services.TenantRecoveryAuditRecord;
using OwnerAuthorization = WebHost::IVA.HotelManagement.Web.Platform.PlatformAuthorization;
using OwnerOptions = WebHost::IVA.HotelManagement.Web.Platform.PlatformOptions;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantRecoveryExportTests
{
    private const string RetryEndpoint = "/Platform/Recovery/CompletePendingRetryArchive";

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetryArchiveOperatorHttpCompletesOnlyReviewedArchiveWithOperationBoundAudit(bool oldLease)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = await PendingRetryArchive(exporter, package, target, false, oldLease);
        var selected = await RetryCase(package, target);
        await using var host = await RetryHost(selected);
        using var owner = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(owner, IsolatedSaasHost.PlatformEmail);
        var before = await EvidenceDigests(source, target); var panel = await OperatorHostDigest(host);
        var original = FilesDigest(Path.GetDirectoryName(JournalPath(target))!);
        var approval = await RetryApproval(owner, selected);
        var auditRoot = host.Services.GetRequiredService<IOptions<OperatorOptions>>().Value.AuditRoot;
        Assert.Empty(Directory.GetFiles(auditRoot)); Assert.Equal(before, await EvidenceDigests(source, target));
        // Both features are enabled; a retry approval still cannot authorize finalization.
        using (var wrong = await IsolatedSaasHost.PostAsync(owner, "/Platform/Recovery", "/Platform/Recovery/CompletePendingFinalization", CompletionFields(selected.Id, approval)))
        {
            Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
            Assert.Contains("RECOVERY_OPERATOR_APPROVAL_INVALID", await wrong.Content.ReadAsStringAsync());
        }
        Assert.Empty(Directory.GetFiles(auditRoot)); Assert.Equal(before, await EvidenceDigests(source, target));
        using var response = await IsolatedSaasHost.PostAsync(owner, "/Platform/Recovery", RetryEndpoint, RetryFields(selected.Id, approval));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.True(response.Headers.CacheControl?.NoStore);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains("data-check=\"retry-completion\">Tekrar hazırlığının arşivlemesi tamamlandı", html);
        Assert.Contains("Normal restore ayrıca başlatılmalıdır", html); Assert.DoesNotContain("name=\"retryApprovalToken\"", html);
        Assert.DoesNotContain("Manuel inceleme gerekli", html);
        Assert.DoesNotContain(target.Root, html); Assert.DoesNotContain(selected.ConnectionString, html); Assert.DoesNotContain(approval, html);
        Assert.DoesNotContain(await source.Db.Reservations.Select(r => r.GuestName).FirstAsync(), html);
        Assert.Equal(original, FilesDigest(Path.Combine(target.Work, reviewed.ArchiveId)));
        Assert.Equal(0, await target.Db.Reservations.CountAsync());
        var after = await EvidenceDigests(source, target);
        for (var i = 0; i < before.Length; i++) if (i != 5) Assert.Equal(before[i], after[i]);
        var id = Regex.Match(html, "/Platform/Recovery/Audit/([0-9a-f]{32})").Groups[1].Value;
        Assert.Matches("^[0-9a-f]{32}$", id);
        using (var scope = host.Services.CreateScope())
        {
            var record = scope.ServiceProvider.GetRequiredService<AuditInterface>().Read(id);
            Assert.Equal("CompletePendingRetryArchive", record.Operation); Assert.Equal("Completed", record.Status);
            Assert.Equal(reviewed.ArchiveId, record.ArchiveId); Assert.Equal(reviewed.ReceiptSha256, record.ReceiptSha256);
            Assert.Equal(reviewed.JournalSha256, record.JournalSha256); Assert.Equal(selected.TenantId, record.TenantId);
            var user = (await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByEmailAsync(IsolatedSaasHost.PlatformEmail))!;
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(user.Id))), record.OwnerSha256);
        }
        using (var replay = await IsolatedSaasHost.PostAsync(owner, "/Platform/Recovery", RetryEndpoint, RetryFields(selected.Id, approval)))
        {
            Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
            Assert.Contains("RESTORE_JOURNAL_REQUIRED", await replay.Content.ReadAsStringAsync());
        }
        Assert.Equal(after, await EvidenceDigests(source, target));
        Assert.Equal(TenantRecoveryEvidenceState.CompletedArchiveVerified, (await ReadEvidence(exporter, package, target, reviewed.ArchiveId)).State);
        Assert.True((await Restore(exporter, package, target)).OfflineRestoreVerified);
        await AssertRetriedContent(source, target, exporter, package);
        Assert.Equal(original, FilesDigest(Path.Combine(target.Work, reviewed.ArchiveId)));
        var final = await EvidenceDigests(source, target);
        foreach (var i in new[] { 0, 1, 3, 6 }) Assert.Equal(before[i], final[i]);
        Assert.Equal(before[2], await target.Digest(excludeRestoredBusiness: true));
        Assert.Equal(before[4], FilesDigest(target.Uploads, target.TenantFiles));
        Assert.Equal(panel, await OperatorHostDigest(host));
        host.Services.GetRequiredService<IOptions<OperatorOptions>>().Value.Cases.Clear();
        using var history = await owner.GetAsync("/Platform/Recovery/Audit/" + id);
        Assert.Equal(HttpStatusCode.OK, history.StatusCode); Assert.True(history.Headers.CacheControl?.NoStore);
        Assert.Contains("data-check=\"audit-operation\">Tekrar hazırlığının arşivlemesini tamamla", WebUtility.HtmlDecode(await history.Content.ReadAsStringAsync()));
        using var anonymous = host.Client(IsolatedSaasHost.PlatformHost);
        using var denied = await anonymous.GetAsync("/Platform/Recovery/Audit/" + id); Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        using var foreign = host.Client("unknown.localhost");
        using var outside = await foreign.GetAsync("/Platform/Recovery/Audit/" + id); Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);
        Assert.Equal(final, await EvidenceDigests(source, target));
        await RetryOperatorSummary("owner-" + oldLease, new
        {
            oldLease, syntheticDataOnly = true, realCookiesMvcAntiforgery = true, completionHttp = 200, replayHttp = 400,
            readOnlyApproval = true, operationPurposeSeparated = true, auditOperation = "CompletePendingRetryArchive",
            auditStatus = "Completed", originalEvidenceAndTimePreserved = true, sourceOtherTenantIdentitySequencesUploadsAndKeysUnchanged = true,
            panelDatabaseUnchanged = true, normalRestoreSeparatelyRevalidatedAndReconciled = true,
            historyRemainsReadableAfterCaseRemoved = true, anonymousAndForeignAuditDenied = true,
            businessTables = 57, businessRows = 17, files = 2, secretsPathsAndGuestDataAbsentFromResponse = true,
            automaticRestoreStarted = false, tenantActivated = false, productionAccepted = false
        });
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("missing", "RECOVERY_OPERATOR_APPROVAL_INVALID")]
    [InlineData("tamper", "RECOVERY_OPERATOR_APPROVAL_INVALID")]
    [InlineData("expired", "RECOVERY_OPERATOR_APPROVAL_INVALID")]
    [InlineData("other-owner", "RECOVERY_OPERATOR_APPROVAL_INVALID")]
    [InlineData("other-case", "RECOVERY_OPERATOR_APPROVAL_INVALID")]
    [InlineData("tenant-changed", "RECOVERY_OPERATOR_APPROVAL_INVALID")]
    [InlineData("finalization-token", "RECOVERY_OPERATOR_APPROVAL_INVALID")]
    [InlineData("offline", "OFFLINE_ACKNOWLEDGEMENT_REQUIRED")]
    [InlineData("decision", "RESTORE_RETRY_COMPLETION_ACKNOWLEDGEMENT_REQUIRED")]
    [InlineData("case-disabled", "RECOVERY_OPERATOR_RETRY_COMPLETION_DISABLED")]
    [InlineData("feature-disabled", "")]
    [InlineData("csrf", "")]
    [InlineData("anonymous", "")]
    [InlineData("foreign-host", "")]
    [InlineData("receipt-changed", "RESTORE_RETRY_COMPLETION_EVIDENCE_CHANGED")]
    [InlineData("row-changed", "RESTORE_RETRY_COMPLETION_MATCH_REQUIRED")]
    [InlineData("file-changed", "RESTORE_RETRY_COMPLETION_MATCH_REQUIRED")]
    [InlineData("evidence-changed", "RECOVERY_OPERATOR_RETRY_COMPLETION_DISABLED")]
    public async Task RetryArchiveOperatorHttpRejectsTransferredStaleOrUnconfirmedApproval(string scenario, string code)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        await PendingRetryArchive(exporter, package, target, false, true);
        var selected = await RetryCase(package, target);
        await using var host = await RetryHost(selected);
        using var owner = host.Client(IsolatedSaasHost.PlatformHost); await IsolatedSaasHost.LoginAsync(owner, IsolatedSaasHost.PlatformEmail);
        var approval = await RetryApproval(owner, selected);
        using var otherOwner = host.Client(IsolatedSaasHost.PlatformHost);
        using var anonymous = host.Client(IsolatedSaasHost.PlatformHost);
        using var foreign = host.Client("unknown.localhost");
        switch (scenario)
        {
            case "missing": approval = ""; break;
            case "tamper": approval = "x" + approval; break;
            case "expired": approval = await RewriteRetryApproval(host, selected, approval, node => node["ExpiresAtUtc"] = DateTimeOffset.UtcNow.AddSeconds(-1).ToString("o")); break;
            case "finalization-token": approval = await RewriteRetryApproval(host, selected, approval, _ => { }, "IVA.TenantRecovery.PendingFinalizationApproval.v1"); break;
            case "other-owner":
                await using (var scope = host.Services.CreateAsyncScope())
                {
                    Assert.True((await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().CreateAsync(new ApplicationUser
                    { UserName = "other-platform@example.test", Email = "other-platform@example.test", FullName = "Synthetic second platform", EmailConfirmed = true }, IsolatedSaasHost.Password)).Succeeded);
                }
                await IsolatedSaasHost.LoginAsync(otherOwner, "other-platform@example.test"); break;
            case "other-case": selected.Id = "prova-02"; break;
            case "tenant-changed": selected.TenantId = Guid.NewGuid(); selected.EvidenceId = "restore-" + selected.TenantId.ToString("N"); break;
            case "case-disabled": selected.AllowPendingRetryArchiveCompletion = false; break;
            case "feature-disabled": host.Services.GetRequiredService<IOptions<OperatorOptions>>().Value.EnablePendingRetryArchiveCompletion = false; break;
            case "receipt-changed": await File.AppendAllTextAsync(Path.Combine(Path.GetDirectoryName(JournalPath(target))!, "retry.json"), " "); break;
            case "row-changed": target.Db.Rooms.Add(new Room { Id = 12345, Name = "SYNTHETIC-PRIVATE", RoomCode = "X" }); await target.Db.SaveChangesAsync(); break;
            case "file-changed": await File.AppendAllTextAsync(Directory.EnumerateFiles(Path.Combine(Path.GetDirectoryName(JournalPath(target))!, "files"), "*", SearchOption.AllDirectories).First(), "synthetic change"); break;
            case "evidence-changed": selected.EvidenceId = "retry-" + target.A.ToString("N") + "-" + Guid.NewGuid().ToString("N"); break;
        }
        var before = await EvidenceDigests(source, target); var panel = await OperatorHostDigest(host);
        var fields = RetryFields(selected.Id, approval);
        if (scenario == "offline") fields.Remove("offlineCopyAcknowledged");
        if (scenario == "decision") fields.Remove("completionAcknowledged");
        using var response = scenario is "csrf" or "anonymous" or "foreign-host"
            ? await (scenario == "anonymous" ? anonymous : scenario == "foreign-host" ? foreign : owner).PostAsync(RetryEndpoint, new FormUrlEncodedContent(fields))
            : await IsolatedSaasHost.PostAsync(scenario == "other-owner" ? otherOwner : owner, "/Platform/Recovery", RetryEndpoint, fields);
        Assert.Equal(scenario is "feature-disabled" or "foreign-host" ? HttpStatusCode.NotFound : scenario == "anonymous" ? HttpStatusCode.Redirect : HttpStatusCode.BadRequest, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        if (code.Length > 0) { Assert.Contains(code, html); Assert.True(response.Headers.CacheControl?.NoStore); }
        Assert.DoesNotContain(target.Root, html); Assert.DoesNotContain(selected.ConnectionString, html);
        Assert.DoesNotContain(approval.Length > 0 ? approval : "IMPOSSIBLE-APPROVAL-SENTINEL", html); Assert.DoesNotContain("SYNTHETIC-PRIVATE", html);
        Assert.DoesNotContain("data-check=\"retry-completion\"", html);
        Assert.Equal(before, await EvidenceDigests(source, target)); Assert.Equal(panel, await OperatorHostDigest(host));
        var auditRoot = host.Services.GetRequiredService<IOptions<OperatorOptions>>().Value.AuditRoot;
        Assert.Equal(scenario is "receipt-changed" or "row-changed" or "file-changed" ? 2 : 0, Directory.GetFiles(auditRoot).Length);
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("published")]
    [InlineData("root-lease")]
    [InlineData("finalization")]
    [InlineData("completed")]
    public async Task RetryArchiveOperatorHttpDoesNotOfferCompletionForUnsupportedEvidence(string scenario)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = scenario == "finalization" ? await PendingCompletion(exporter, package, target)
            : await PendingRetryArchive(exporter, package, target, false, true, scenario == "published" ? TenantRecoveryRetryPhase.DecisionRecorded
                : scenario == "root-lease" ? TenantRecoveryRetryPhase.FilesQuarantined : TenantRecoveryRetryPhase.LeaseArchived);
        var selected = await RetryCase(package, target);
        if (scenario == "completed") { await CompleteRetryArchive(exporter, package, target, reviewed); selected.EvidenceId = reviewed.ArchiveId; }
        await using var host = await RetryHost(selected);
        using var owner = host.Client(IsolatedSaasHost.PlatformHost); await IsolatedSaasHost.LoginAsync(owner, IsolatedSaasHost.PlatformEmail);
        var before = await EvidenceDigests(source, target);
        using var response = await IsolatedSaasHost.PostAsync(owner, "/Platform/Recovery", "/Platform/Recovery/Inspect", new() { ["caseId"] = selected.Id, ["offlineCopyAcknowledged"] = "true" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("name=\"retryApprovalToken\"", await response.Content.ReadAsStringAsync());
        Assert.Equal(before, await EvidenceDigests(source, target));
        Assert.Empty(Directory.GetFiles(host.Services.GetRequiredService<IOptions<OperatorOptions>>().Value.AuditRoot));
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("changed-row")]
    [InlineData("missing-storage")]
    [InlineData("outcome-failure")]
    [InlineData("legacy-audit")]
    public async Task RetryArchiveOperatorHttpRequiresDurableOperationSpecificAuditBeforeSuccess(string scenario)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = await PendingRetryArchive(exporter, package, target, false, true);
        var selected = await RetryCase(package, target);
        await using var host = await RetryHost(selected, services =>
        {
            if (scenario == "outcome-failure") services.AddScoped<AuditInterface>(sp => new RetryOutcomeFailureAudit(ActivatorUtilities.CreateInstance<Audit>(sp)));
            if (scenario == "legacy-audit") services.AddScoped<AuditInterface>(sp => new OutcomeFailureAudit(ActivatorUtilities.CreateInstance<Audit>(sp)));
        });
        using var owner = host.Client(IsolatedSaasHost.PlatformHost); await IsolatedSaasHost.LoginAsync(owner, IsolatedSaasHost.PlatformEmail);
        var approval = await RetryApproval(owner, selected);
        var root = host.Services.GetRequiredService<IOptions<OperatorOptions>>().Value.AuditRoot;
        if (scenario == "missing-storage") Directory.Delete(root);
        if (scenario == "changed-row") { target.Db.Rooms.Add(new Room { Id = 12345, Name = "SYNTHETIC-PRIVATE", RoomCode = "X" }); await target.Db.SaveChangesAsync(); }
        var before = await EvidenceDigests(source, target); var panel = await OperatorHostDigest(host);
        var original = FilesDigest(Path.GetDirectoryName(JournalPath(target))!);
        using var response = await IsolatedSaasHost.PostAsync(owner, "/Platform/Recovery", RetryEndpoint, RetryFields(selected.Id, approval));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode); Assert.True(response.Headers.CacheControl?.NoStore);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        var code = scenario == "changed-row" ? "RESTORE_RETRY_COMPLETION_MATCH_REQUIRED" : scenario == "missing-storage" ? "RECOVERY_OPERATOR_AUDIT_UNAVAILABLE"
            : scenario == "legacy-audit" ? "RECOVERY_OPERATOR_AUDIT_REQUIRED" : "RECOVERY_OPERATOR_AUDIT_RESULT_REQUIRED";
        Assert.Contains(code, html); Assert.DoesNotContain("data-check=\"retry-completion\"", html);
        Assert.DoesNotContain(target.Root, html); Assert.DoesNotContain(selected.ConnectionString, html); Assert.DoesNotContain(approval, html);
        var match = Regex.Match(html, "/Platform/Recovery/Audit/([0-9a-f]{32})");
        Assert.Equal(scenario is "changed-row" or "outcome-failure", match.Success);
        if (match.Success)
        {
            using var scope = host.Services.CreateScope();
            var record = scope.ServiceProvider.GetRequiredService<AuditInterface>().Read(match.Groups[1].Value);
            Assert.Equal("CompletePendingRetryArchive", record.Operation);
            Assert.Equal(scenario == "outcome-failure" ? "PendingReview" : "ReviewRequired", record.Status);
            using var reply = await owner.GetAsync("/Platform/Recovery/Audit/" + record.OperationId);
            Assert.Equal(HttpStatusCode.OK, reply.StatusCode); Assert.True(reply.Headers.CacheControl?.NoStore);
        }
        var after = await EvidenceDigests(source, target);
        for (var i = 0; i < before.Length; i++) if (i != 5 || scenario != "outcome-failure") Assert.Equal(before[i], after[i]);
        Assert.Equal(panel, await OperatorHostDigest(host));
        if (scenario == "outcome-failure") Assert.Equal(original, FilesDigest(Path.Combine(target.Work, reviewed.ArchiveId)));
        else Assert.Equal(original, FilesDigest(Path.GetDirectoryName(JournalPath(target))!));
        if (scenario == "missing-storage") Assert.False(Directory.Exists(root));
        else Assert.Equal(scenario == "legacy-audit" ? 0 : scenario == "outcome-failure" ? 1 : 2, Directory.GetFiles(root).Length);
        await RetryOperatorSummary(scenario, new
        {
            syntheticDataOnly = true, realCookiesMvcAntiforgery = true, completionHttp = 400, errorCode = code,
            auditIntentCreated = match.Success, auditOutcomeCreated = scenario == "changed-row", successShown = false,
            originalEvidenceAndTimePreserved = true, sourceOtherTenantIdentitySequencesUploadsAndKeysUnchanged = true,
            panelDatabaseUnchanged = true, targetArchived = scenario == "outcome-failure", normalRestoreStarted = false,
            secretsPathsAndGuestDataAbsentFromResponse = true, automaticRestoreStarted = false, tenantActivated = false, productionAccepted = false
        });
    }

    [Theory]
    [InlineData("anonymous", "RECOVERY_OPERATOR_FORBIDDEN")]
    [InlineData("hotel-owner", "RECOVERY_OPERATOR_FORBIDDEN")]
    [InlineData("disabled", "RECOVERY_OPERATOR_DISABLED")]
    [InlineData("write-disabled", "RECOVERY_OPERATOR_RETRY_COMPLETION_DISABLED")]
    [InlineData("unknown-case", "RECOVERY_OPERATOR_CASE_NOT_FOUND")]
    [InlineData("case-disabled", "RECOVERY_OPERATOR_RETRY_COMPLETION_DISABLED")]
    [InlineData("offline", "OFFLINE_ACKNOWLEDGEMENT_REQUIRED")]
    public async Task RetryArchiveOperatorServiceAuthorizesBeforeOpeningTarget(string scenario, string code)
    {
        var selected = new OperatorCase { Id = "prova-01", TenantId = Guid.NewGuid(), ConnectionString = "SYNTHETIC-PRIVATE-MUST-NOT-OPEN", AllowPendingRetryArchiveCompletion = scenario != "case-disabled" };
        selected.EvidenceId = "restore-" + selected.TenantId.ToString("N");
        var settings = new OperatorOptions { Enabled = scenario != "disabled", EnablePendingFinalizationCompletion = true,
            EnablePendingRetryArchiveCompletion = scenario != "write-disabled", Cases = [selected] };
        var service = new Operator(Options.Create(settings), new OwnerAuthorization(Options.Create(new OwnerOptions { Owners = [IsolatedSaasHost.PlatformEmail] })));
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("amr", "mfa"), new Claim(ClaimTypes.Email, scenario == "hotel-owner" ? "hotel@example.test" : IsolatedSaasHost.PlatformEmail),
            new Claim(ClaimTypes.NameIdentifier, "synthetic-owner"), new Claim(ClaimTypes.Role, "Owner"), new Claim(ClaimTypes.Role, "Admin")], scenario == "anonymous" ? null : "Synthetic"));
        var result = await service.CompletePendingRetryArchiveAsync(principal, scenario == "unknown-case" ? "unknown" : selected.Id, "bad", scenario != "offline", true);
        Assert.Equal(code, result.ErrorCode); Assert.True(result.ReadOnly); Assert.False(result.WriteAttempted); Assert.Null(result.RetryCompletion);
    }

    private static async Task<OperatorCase> RetryCase(TenantRecoveryPackage package, RestoreTarget target)
    {
        var selected = await CompletionCase(package, target); selected.AllowPendingRetryArchiveCompletion = true; return selected;
    }

    private static Task<IsolatedSaasHost> RetryHost(OperatorCase selected, Action<IServiceCollection>? configure = null) => CompletionHost(selected, services =>
    {
        services.Configure<OperatorOptions>(o => o.EnablePendingRetryArchiveCompletion = true); configure?.Invoke(services);
    });

    private static async Task<string> RetryApproval(HttpClient owner, OperatorCase selected)
    {
        using var response = await IsolatedSaasHost.PostAsync(owner, "/Platform/Recovery", "/Platform/Recovery/Inspect", new() { ["caseId"] = selected.Id, ["offlineCopyAcknowledged"] = "true" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.True(response.Headers.CacheControl?.NoStore);
        var html = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("name=\"approvalToken\"", html);
        var match = Regex.Match(html, "name=\"retryApprovalToken\" value=\"([^\"]+)\"");
        Assert.True(match.Success, "A retry archive approval was not rendered."); return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    private static Dictionary<string, string> RetryFields(string id, string approval)
    {
        var fields = CompletionFields(id, approval); fields.Remove("approvalToken"); fields["retryApprovalToken"] = approval; return fields;
    }

    private static async Task<string> RewriteRetryApproval(IsolatedSaasHost host, OperatorCase selected, string token, Action<JsonObject> change, string? purpose = null)
    {
        using var scope = host.Services.CreateScope();
        var user = (await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByEmailAsync(IsolatedSaasHost.PlatformEmail))!;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(user.Id)));
        var provider = host.Services.GetRequiredService<IDataProtectionProvider>();
        var protector = provider.CreateProtector("IVA.TenantRecovery.PendingRetryArchiveApproval.v1", selected.Id, hash);
        var node = JsonNode.Parse(protector.Unprotect(token))!.AsObject(); change(node);
        return (purpose == null ? protector : provider.CreateProtector(purpose, selected.Id, hash)).Protect(node.ToJsonString());
    }

    private static async Task RetryOperatorSummary(string name, object result)
    {
        var folder = Path.Combine(FindRepo(), "tmp", "saas-readiness", "retry-operator"); Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, name + ".json"), JsonSerializer.Serialize(new
        { format = "iva-tenant-retry-operator-v1", measuredAtUtc = DateTimeOffset.UtcNow, name, result }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private sealed class RetryOutcomeFailureAudit(AuditInterface inner) : AuditInterface
    {
        public AuditAttempt Begin(OperatorCase selected, string owner, string receipt, string journal) => inner.Begin(selected, owner, receipt, journal);
        public AuditAttempt BeginRetryArchive(OperatorCase selected, string owner, string receipt, string journal) => inner.BeginRetryArchive(selected, owner, receipt, journal);
        public AuditRecord Finish(AuditAttempt attempt, string? code, string? archive) => throw new IOException("SYNTHETIC-PRIVATE");
        public AuditRecord Read(string id) => inner.Read(id);
    }
}
