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
    private const string PreparationEndpoint = "/Platform/Recovery/PreparePendingRetryArchive";

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RetryPreparationOperatorHttpKeepsPreparedAuditSeparateFromArchiveAndRestore(bool staged, bool oldLease)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = await PendingRetryArchive(exporter, package, target, staged, oldLease,
            staged ? TenantRecoveryRetryPhase.FilesQuarantined : TenantRecoveryRetryPhase.DecisionRecorded);
        var selected = await PreparationCase(package, target);
        await using var host = await PreparationHost(selected);
        using var owner = host.Client(IsolatedSaasHost.PlatformHost); await IsolatedSaasHost.LoginAsync(owner, IsolatedSaasHost.PlatformEmail);
        var before = await EvidenceDigests(source, target); var panel = await OperatorHostDigest(host);
        var otherUploads = FilesDigest(target.Uploads, target.TenantFiles);
        var operation = Path.GetDirectoryName(JournalPath(target))!;
        var journal = await File.ReadAllBytesAsync(JournalPath(target));
        var receipt = await File.ReadAllBytesAsync(Path.Combine(operation, "retry.json"));
        var approval = await PreparationApproval(owner, selected);
        var auditRoot = host.Services.GetRequiredService<IOptions<OperatorOptions>>().Value.AuditRoot;
        Assert.Empty(Directory.GetFiles(auditRoot)); Assert.Equal(before, await EvidenceDigests(source, target));
        foreach (var endpoint in new[] { "/Platform/Recovery/CompletePendingFinalization", RetryEndpoint })
        {
            using var wrong = await IsolatedSaasHost.PostAsync(owner, "/Platform/Recovery", endpoint,
                endpoint == RetryEndpoint ? RetryFields(selected.Id, approval) : CompletionFields(selected.Id, approval));
            Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
            Assert.Contains("RECOVERY_OPERATOR_APPROVAL_INVALID", await wrong.Content.ReadAsStringAsync());
        }
        Assert.Empty(Directory.GetFiles(auditRoot)); Assert.Equal(before, await EvidenceDigests(source, target));
        using var response = await IsolatedSaasHost.PostAsync(owner, "/Platform/Recovery", PreparationEndpoint, PreparationFields(selected.Id, approval));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.True(response.Headers.CacheControl?.NoStore);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains("data-check=\"retry-preparation\">Dosya ve kilit hazırlığı tamamlandı", html);
        Assert.Contains("Hazırlık tamamlandı; arşivleme bekliyor", html);
        Assert.Contains("İşlem dizini arşivlenmedi", html);
        Assert.DoesNotContain("name=\"retryPreparationToken\"", html); Assert.DoesNotContain("name=\"retryApprovalToken\"", html);
        Assert.DoesNotContain("data-check=\"retry-completion\"", html); Assert.DoesNotContain("Manuel inceleme gerekli", html);
        Assert.DoesNotContain(target.Root, html); Assert.DoesNotContain(selected.ConnectionString, html); Assert.DoesNotContain(approval, html);
        Assert.DoesNotContain(await source.Db.Reservations.Select(r => r.GuestName).FirstAsync(), html);
        Assert.Equal(journal, await File.ReadAllBytesAsync(JournalPath(target)));
        Assert.Equal(receipt, await File.ReadAllBytesAsync(Path.Combine(operation, "retry.json")));
        Assert.False(Directory.Exists(Path.Combine(target.Work, reviewed.ArchiveId)) || Directory.Exists(target.TenantFiles));
        Assert.Equal(0, await target.Db.Reservations.CountAsync());
        var prepared = await ReadEvidence(exporter, package, target, selected.EvidenceId!);
        Assert.Equal(reviewed.RecordedAtUtc, prepared.RecordedAtUtc); Assert.False(prepared.RootLeasePresent);
        Assert.Equal(oldLease, prepared.ArchivedLeasePresent); Assert.True(prepared.Current.StagedFilesMatch);
        var after = await EvidenceDigests(source, target);
        foreach (var i in new[] { 0, 1, 2, 3, 6 }) Assert.Equal(before[i], after[i]);
        Assert.Equal(otherUploads, FilesDigest(target.Uploads, target.TenantFiles)); Assert.Equal(panel, await OperatorHostDigest(host));
        var id = Regex.Match(html, "/Platform/Recovery/Audit/([0-9a-f]{32})").Groups[1].Value;
        Assert.Matches("^[0-9a-f]{32}$", id);
        using (var scope = host.Services.CreateScope())
        {
            var record = scope.ServiceProvider.GetRequiredService<AuditInterface>().Read(id);
            Assert.Equal("PreparePendingRetryArchive", record.Operation); Assert.Equal("Prepared", record.Status);
            Assert.Null(record.ArchiveId); Assert.Equal(reviewed.ArchiveId, record.PreparedArchiveId);
            Assert.Equal(reviewed.ReceiptSha256, record.ReceiptSha256); Assert.Equal(reviewed.JournalSha256, record.JournalSha256);
            Assert.Equal(selected.TenantId, record.TenantId);
            var user = (await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByEmailAsync(IsolatedSaasHost.PlatformEmail))!;
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(user.Id))), record.OwnerSha256);
        }
        var intent = await File.ReadAllBytesAsync(Path.Combine(auditRoot, id + ".intent.json"));
        var outcome = await File.ReadAllBytesAsync(Path.Combine(auditRoot, id + ".outcome.json"));
        using (var replay = await IsolatedSaasHost.PostAsync(owner, "/Platform/Recovery", PreparationEndpoint, PreparationFields(selected.Id, approval)))
        {
            Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
            Assert.Contains("RESTORE_RETRY_PREPARATION_MATCH_REQUIRED", await replay.Content.ReadAsStringAsync());
        }
        Assert.Equal(after, await EvidenceDigests(source, target));
        await Error("RESTORE_RECONCILIATION_REQUIRED", () => Restore(exporter, package, target));
        var original = FilesDigest(operation);
        var archiveApproval = await RetryApproval(owner, selected);
        using (var complete = await IsolatedSaasHost.PostAsync(owner, "/Platform/Recovery", RetryEndpoint, RetryFields(selected.Id, archiveApproval)))
            Assert.Equal(HttpStatusCode.OK, complete.StatusCode);
        Assert.Equal(original, FilesDigest(Path.Combine(target.Work, reviewed.ArchiveId)));
        Assert.True((await Restore(exporter, package, target)).OfflineRestoreVerified);
        await AssertRetriedContent(source, target, exporter, package);
        Assert.Equal(original, FilesDigest(Path.Combine(target.Work, reviewed.ArchiveId)));
        var final = await EvidenceDigests(source, target);
        foreach (var i in new[] { 0, 1, 3, 6 }) Assert.Equal(before[i], final[i]);
        Assert.Equal(before[2], await target.Digest(excludeRestoredBusiness: true));
        Assert.Equal(otherUploads, FilesDigest(target.Uploads, target.TenantFiles)); Assert.Equal(panel, await OperatorHostDigest(host));
        Assert.Equal(intent, await File.ReadAllBytesAsync(Path.Combine(auditRoot, id + ".intent.json")));
        Assert.Equal(outcome, await File.ReadAllBytesAsync(Path.Combine(auditRoot, id + ".outcome.json")));
        host.Services.GetRequiredService<IOptions<OperatorOptions>>().Value.Cases.Clear();
        using var history = await owner.GetAsync("/Platform/Recovery/Audit/" + id);
        Assert.Equal(HttpStatusCode.OK, history.StatusCode); Assert.True(history.Headers.CacheControl?.NoStore);
        Assert.Contains("Hazırlık tamamlandı; arşivleme bekliyor", WebUtility.HtmlDecode(await history.Content.ReadAsStringAsync()));
        using var anonymous = host.Client(IsolatedSaasHost.PlatformHost);
        using var denied = await anonymous.GetAsync("/Platform/Recovery/Audit/" + id); Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        using var foreign = host.Client("unknown.localhost");
        using var outside = await foreign.GetAsync("/Platform/Recovery/Audit/" + id); Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);
        await PreparationOperatorSummary($"owner-{staged}-{oldLease}", new
        {
            staged, oldLease, syntheticDataOnly = true, realCookiesMvcAntiforgery = true, preparationHttp = 200,
            approvalReadOnlyAndPurposeSeparated = true, auditOperation = "PreparePendingRetryArchive", auditStatus = "Prepared",
            archiveIdAbsentAndPreparedArchiveIdBound = true, originalDecisionEvidenceTimeAndAuditBytesPreserved = true,
            sourceOtherTenantIdentitySequencesOtherUploadsAndKeysUnchanged = true, panelDatabaseUnchanged = true,
            separateArchiveApprovalCompletionAndNormalRestoreReconciled = true, historyReadableAfterCaseRemoved = true,
            anonymousAndForeignAuditDenied = true, businessTables = 57, businessRows = 17, files = 2,
            secretsPathsAndGuestDataAbsentFromResponse = true, automaticRestoreStarted = false, tenantActivated = false, productionAccepted = false
        });
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("missing", "RECOVERY_OPERATOR_APPROVAL_INVALID")]
    [InlineData("tamper", "RECOVERY_OPERATOR_APPROVAL_INVALID")]
    [InlineData("expired", "RECOVERY_OPERATOR_APPROVAL_INVALID")]
    [InlineData("other-owner", "RECOVERY_OPERATOR_APPROVAL_INVALID")]
    [InlineData("other-case", "RECOVERY_OPERATOR_APPROVAL_INVALID")]
    [InlineData("tenant-changed", "RECOVERY_OPERATOR_APPROVAL_INVALID")]
    [InlineData("archive-token", "RECOVERY_OPERATOR_APPROVAL_INVALID")]
    [InlineData("finalization-token", "RECOVERY_OPERATOR_APPROVAL_INVALID")]
    [InlineData("offline", "OFFLINE_ACKNOWLEDGEMENT_REQUIRED")]
    [InlineData("decision", "RESTORE_RETRY_PREPARATION_ACKNOWLEDGEMENT_REQUIRED")]
    [InlineData("case-disabled", "RECOVERY_OPERATOR_RETRY_PREPARATION_DISABLED")]
    [InlineData("feature-disabled", "")]
    [InlineData("csrf", "")]
    [InlineData("anonymous", "")]
    [InlineData("foreign-host", "")]
    [InlineData("receipt-changed", "RESTORE_RETRY_PREPARATION_EVIDENCE_CHANGED")]
    [InlineData("row-changed", "RESTORE_RETRY_PREPARATION_MATCH_REQUIRED")]
    [InlineData("file-changed", "RESTORE_RETRY_PREPARATION_MATCH_REQUIRED")]
    [InlineData("evidence-changed", "RECOVERY_OPERATOR_RETRY_PREPARATION_DISABLED")]
    [InlineData("both-leases", "RESTORE_RETRY_PREPARATION_MATCH_REQUIRED")]
    public async Task RetryPreparationOperatorHttpRejectsTransferredStaleOrUnconfirmedApproval(string scenario, string code)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        await PendingRetryArchive(exporter, package, target, false, true, TenantRecoveryRetryPhase.DecisionRecorded);
        var selected = await PreparationCase(package, target);
        await using var host = await PreparationHost(selected);
        using var owner = host.Client(IsolatedSaasHost.PlatformHost); await IsolatedSaasHost.LoginAsync(owner, IsolatedSaasHost.PlatformEmail);
        var approval = await PreparationApproval(owner, selected);
        using var otherOwner = host.Client(IsolatedSaasHost.PlatformHost);
        using var anonymous = host.Client(IsolatedSaasHost.PlatformHost); using var foreign = host.Client("unknown.localhost");
        switch (scenario)
        {
            case "missing": approval = ""; break;
            case "tamper": approval = "x" + approval; break;
            case "expired": approval = await RewritePreparationApproval(host, selected, approval, node => node["ExpiresAtUtc"] = DateTimeOffset.UtcNow.AddSeconds(-1).ToString("o")); break;
            case "archive-token": approval = await RewritePreparationApproval(host, selected, approval, _ => { }, "IVA.TenantRecovery.PendingRetryArchiveApproval.v1"); break;
            case "finalization-token": approval = await RewritePreparationApproval(host, selected, approval, _ => { }, "IVA.TenantRecovery.PendingFinalizationApproval.v1"); break;
            case "other-owner":
                await using (var scope = host.Services.CreateAsyncScope())
                    Assert.True((await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().CreateAsync(new ApplicationUser
                    { UserName = "other-platform@example.test", Email = "other-platform@example.test", FullName = "Synthetic second owner", EmailConfirmed = true }, IsolatedSaasHost.Password)).Succeeded);
                await IsolatedSaasHost.LoginAsync(otherOwner, "other-platform@example.test"); break;
            case "other-case": selected.Id = "prova-02"; break;
            case "tenant-changed": selected.TenantId = Guid.NewGuid(); selected.EvidenceId = "restore-" + selected.TenantId.ToString("N"); break;
            case "case-disabled": selected.AllowPendingRetryArchivePreparation = false; break;
            case "feature-disabled": host.Services.GetRequiredService<IOptions<OperatorOptions>>().Value.EnablePendingRetryArchivePreparation = false; break;
            case "receipt-changed": await File.AppendAllTextAsync(Path.Combine(Path.GetDirectoryName(JournalPath(target))!, "retry.json"), " "); break;
            case "row-changed": target.Db.Rooms.Add(new Room { Id = 12345, Name = "SYNTHETIC-PRIVATE", RoomCode = "X" }); await target.Db.SaveChangesAsync(); break;
            case "file-changed": await File.AppendAllTextAsync(Directory.EnumerateFiles(target.TenantFiles, "*", SearchOption.AllDirectories).First(), "synthetic change"); break;
            case "evidence-changed": selected.EvidenceId = "retry-" + target.A.ToString("N") + "-" + Guid.NewGuid().ToString("N"); break;
            case "both-leases": await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(JournalPath(target))!, "previous-lease"), "SYNTHETIC-CONFLICT"); break;
        }
        var before = await EvidenceDigests(source, target); var panel = await OperatorHostDigest(host);
        var fields = PreparationFields(selected.Id, approval);
        if (scenario == "offline") fields.Remove("offlineCopyAcknowledged");
        if (scenario == "decision") fields.Remove("preparationAcknowledged");
        using var response = scenario is "csrf" or "anonymous" or "foreign-host"
            ? await (scenario == "anonymous" ? anonymous : scenario == "foreign-host" ? foreign : owner).PostAsync(PreparationEndpoint, new FormUrlEncodedContent(fields))
            : await IsolatedSaasHost.PostAsync(scenario == "other-owner" ? otherOwner : owner, "/Platform/Recovery", PreparationEndpoint, fields);
        Assert.Equal(scenario is "feature-disabled" or "foreign-host" ? HttpStatusCode.NotFound : scenario == "anonymous" ? HttpStatusCode.Redirect : HttpStatusCode.BadRequest, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        if (code.Length > 0) { Assert.Contains(code, html); Assert.True(response.Headers.CacheControl?.NoStore); }
        Assert.DoesNotContain(target.Root, html); Assert.DoesNotContain(selected.ConnectionString, html); Assert.DoesNotContain("SYNTHETIC-PRIVATE", html);
        Assert.DoesNotContain(approval.Length > 0 ? approval : "IMPOSSIBLE-APPROVAL-SENTINEL", html); Assert.DoesNotContain("data-check=\"retry-preparation\"", html);
        Assert.Equal(before, await EvidenceDigests(source, target)); Assert.Equal(panel, await OperatorHostDigest(host));
        Assert.Equal(scenario is "receipt-changed" or "row-changed" or "file-changed" or "both-leases" ? 2 : 0,
            Directory.GetFiles(host.Services.GetRequiredService<IOptions<OperatorOptions>>().Value.AuditRoot).Length);
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("finalization")]
    [InlineData("late")]
    [InlineData("completed")]
    [InlineData("conflict")]
    public async Task RetryPreparationOperatorHttpDoesNotOfferPreparationForUnsupportedEvidence(string scenario)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = scenario == "finalization" ? await PendingCompletion(exporter, package, target)
            : await PendingRetryArchive(exporter, package, target, false, true,
                scenario is "late" or "completed" ? TenantRecoveryRetryPhase.LeaseArchived : TenantRecoveryRetryPhase.DecisionRecorded);
        var selected = await PreparationCase(package, target);
        if (scenario == "completed") { await CompleteRetryArchive(exporter, package, target, reviewed); selected.EvidenceId = reviewed.ArchiveId; }
        if (scenario == "conflict") { target.Db.Rooms.Add(new Room { Id = 12345, Name = "Synthetic conflict", RoomCode = "X" }); await target.Db.SaveChangesAsync(); }
        await using var host = await PreparationHost(selected);
        using var owner = host.Client(IsolatedSaasHost.PlatformHost); await IsolatedSaasHost.LoginAsync(owner, IsolatedSaasHost.PlatformEmail);
        var before = await EvidenceDigests(source, target);
        using var response = await IsolatedSaasHost.PostAsync(owner, "/Platform/Recovery", "/Platform/Recovery/Inspect", new() { ["caseId"] = selected.Id, ["offlineCopyAcknowledged"] = "true" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.DoesNotContain("name=\"retryPreparationToken\"", await response.Content.ReadAsStringAsync());
        Assert.Equal(before, await EvidenceDigests(source, target));
        Assert.Empty(Directory.GetFiles(host.Services.GetRequiredService<IOptions<OperatorOptions>>().Value.AuditRoot));
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("changed-row")]
    [InlineData("missing-storage")]
    [InlineData("outcome-failure")]
    [InlineData("legacy-audit")]
    public async Task RetryPreparationOperatorHttpRequiresDurablePreparationAuditBeforeSuccess(string scenario)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = await PendingRetryArchive(exporter, package, target, false, true, TenantRecoveryRetryPhase.DecisionRecorded);
        var selected = await PreparationCase(package, target);
        await using var host = await PreparationHost(selected, services =>
        {
            if (scenario == "outcome-failure") services.AddScoped<AuditInterface>(sp => new PreparationOutcomeFailureAudit(ActivatorUtilities.CreateInstance<Audit>(sp)));
            if (scenario == "legacy-audit") services.AddScoped<AuditInterface>(sp => new RetryOutcomeFailureAudit(ActivatorUtilities.CreateInstance<Audit>(sp)));
        });
        using var owner = host.Client(IsolatedSaasHost.PlatformHost); await IsolatedSaasHost.LoginAsync(owner, IsolatedSaasHost.PlatformEmail);
        var approval = await PreparationApproval(owner, selected);
        var root = host.Services.GetRequiredService<IOptions<OperatorOptions>>().Value.AuditRoot;
        if (scenario == "missing-storage") Directory.Delete(root);
        if (scenario == "changed-row") { target.Db.Rooms.Add(new Room { Id = 12345, Name = "SYNTHETIC-PRIVATE", RoomCode = "X" }); await target.Db.SaveChangesAsync(); }
        var before = await EvidenceDigests(source, target); var panel = await OperatorHostDigest(host);
        using var response = await IsolatedSaasHost.PostAsync(owner, "/Platform/Recovery", PreparationEndpoint, PreparationFields(selected.Id, approval));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode); Assert.True(response.Headers.CacheControl?.NoStore);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        var code = scenario == "changed-row" ? "RESTORE_RETRY_PREPARATION_MATCH_REQUIRED" : scenario == "missing-storage" ? "RECOVERY_OPERATOR_AUDIT_UNAVAILABLE"
            : scenario == "legacy-audit" ? "RECOVERY_OPERATOR_AUDIT_REQUIRED" : "RECOVERY_OPERATOR_AUDIT_RESULT_REQUIRED";
        Assert.Contains(code, html); Assert.DoesNotContain("data-check=\"retry-preparation\"", html);
        Assert.DoesNotContain(target.Root, html); Assert.DoesNotContain(selected.ConnectionString, html); Assert.DoesNotContain(approval, html);
        var match = Regex.Match(html, "/Platform/Recovery/Audit/([0-9a-f]{32})");
        Assert.Equal(scenario is "changed-row" or "outcome-failure", match.Success);
        if (match.Success)
        {
            using var scope = host.Services.CreateScope();
            var record = scope.ServiceProvider.GetRequiredService<AuditInterface>().Read(match.Groups[1].Value);
            Assert.Equal("PreparePendingRetryArchive", record.Operation);
            Assert.Equal(scenario == "outcome-failure" ? "PendingReview" : "ReviewRequired", record.Status);
            Assert.Null(record.ArchiveId); Assert.Null(record.PreparedArchiveId);
            using var read = await owner.GetAsync("/Platform/Recovery/Audit/" + record.OperationId);
            Assert.Equal(HttpStatusCode.OK, read.StatusCode); Assert.True(read.Headers.CacheControl?.NoStore);
        }
        var after = await EvidenceDigests(source, target);
        foreach (var i in new[] { 0, 1, 2, 3, 6 }) Assert.Equal(before[i], after[i]);
        if (scenario != "outcome-failure") Assert.Equal(before, after);
        else
        {
            Assert.False(Directory.Exists(target.TenantFiles)); Assert.True(Directory.Exists(Path.Combine(Path.GetDirectoryName(JournalPath(target))!, "files")));
            Assert.False((await ReadEvidence(exporter, package, target, selected.EvidenceId!)).RootLeasePresent);
        }
        Assert.False(Directory.Exists(Path.Combine(target.Work, reviewed.ArchiveId))); Assert.Equal(panel, await OperatorHostDigest(host));
        if (scenario == "missing-storage") Assert.False(Directory.Exists(root));
        else Assert.Equal(scenario == "legacy-audit" ? 0 : scenario == "outcome-failure" ? 1 : 2, Directory.GetFiles(root).Length);
        await PreparationOperatorSummary(scenario, new
        {
            syntheticDataOnly = true, realCookiesMvcAntiforgery = true, preparationHttp = 400, errorCode = code,
            auditIntentCreated = match.Success, auditOutcomeCreated = scenario == "changed-row", successShown = false,
            preparedFilesWithoutOutcome = scenario == "outcome-failure", targetArchived = false,
            sourceOtherTenantIdentitySequencesAndKeysUnchanged = true, panelDatabaseUnchanged = true,
            secretsPathsAndGuestDataAbsentFromResponse = true, automaticRestoreStarted = false, tenantActivated = false, productionAccepted = false
        });
    }

    [Theory]
    [InlineData("anonymous", "RECOVERY_OPERATOR_FORBIDDEN")]
    [InlineData("hotel-owner", "RECOVERY_OPERATOR_FORBIDDEN")]
    [InlineData("disabled", "RECOVERY_OPERATOR_DISABLED")]
    [InlineData("write-disabled", "RECOVERY_OPERATOR_RETRY_PREPARATION_DISABLED")]
    [InlineData("unknown-case", "RECOVERY_OPERATOR_CASE_NOT_FOUND")]
    [InlineData("case-disabled", "RECOVERY_OPERATOR_RETRY_PREPARATION_DISABLED")]
    [InlineData("offline", "OFFLINE_ACKNOWLEDGEMENT_REQUIRED")]
    [InlineData("decision", "RESTORE_RETRY_PREPARATION_ACKNOWLEDGEMENT_REQUIRED")]
    [InlineData("approval", "RECOVERY_OPERATOR_APPROVAL_INVALID")]
    public async Task RetryPreparationOperatorServiceAuthorizesBeforeOpeningTarget(string scenario, string code)
    {
        var selected = new OperatorCase { Id = "prova-01", TenantId = Guid.NewGuid(), ConnectionString = "SYNTHETIC-PRIVATE-MUST-NOT-OPEN",
            AllowPendingRetryArchivePreparation = scenario != "case-disabled", AllowPendingRetryArchiveCompletion = true, AllowPendingFinalizationCompletion = true };
        selected.EvidenceId = "restore-" + selected.TenantId.ToString("N");
        var settings = new OperatorOptions { Enabled = scenario != "disabled", EnablePendingFinalizationCompletion = true,
            EnablePendingRetryArchiveCompletion = true, EnablePendingRetryArchivePreparation = scenario != "write-disabled", Cases = [selected] };
        var service = new Operator(Options.Create(settings), new OwnerAuthorization(Options.Create(new OwnerOptions { Owners = [IsolatedSaasHost.PlatformEmail] })));
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("amr", "mfa"), new Claim(ClaimTypes.Email, scenario == "hotel-owner" ? "hotel@example.test" : IsolatedSaasHost.PlatformEmail),
            new Claim(ClaimTypes.NameIdentifier, "synthetic-owner"), new Claim(ClaimTypes.Role, "Owner"), new Claim(ClaimTypes.Role, "Admin")], scenario == "anonymous" ? null : "Synthetic"));
        var result = await service.PreparePendingRetryArchiveAsync(principal, scenario == "unknown-case" ? "unknown" : selected.Id, "bad", scenario != "offline", scenario != "decision");
        Assert.Equal(code, result.ErrorCode); Assert.True(result.ReadOnly); Assert.False(result.WriteAttempted); Assert.Null(result.RetryPreparation);
    }

    private static async Task<OperatorCase> PreparationCase(TenantRecoveryPackage package, RestoreTarget target)
    {
        var selected = await RetryCase(package, target); selected.AllowPendingRetryArchivePreparation = true; return selected;
    }
    private static Task<IsolatedSaasHost> PreparationHost(OperatorCase selected, Action<IServiceCollection>? configure = null) => RetryHost(selected, services =>
    {
        services.Configure<OperatorOptions>(o => o.EnablePendingRetryArchivePreparation = true); configure?.Invoke(services);
    });
    private static async Task<string> PreparationApproval(HttpClient owner, OperatorCase selected)
    {
        using var response = await IsolatedSaasHost.PostAsync(owner, "/Platform/Recovery", "/Platform/Recovery/Inspect", new() { ["caseId"] = selected.Id, ["offlineCopyAcknowledged"] = "true" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.True(response.Headers.CacheControl?.NoStore);
        var html = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("name=\"approvalToken\"", html); Assert.DoesNotContain("name=\"retryApprovalToken\"", html);
        var match = Regex.Match(html, "name=\"retryPreparationToken\" value=\"([^\"]+)\"");
        Assert.True(match.Success, "A preparation approval was not rendered."); return WebUtility.HtmlDecode(match.Groups[1].Value);
    }
    private static Dictionary<string, string> PreparationFields(string id, string approval)
    {
        var fields = CompletionFields(id, approval); fields.Remove("approvalToken"); fields.Remove("completionAcknowledged");
        fields["retryPreparationToken"] = approval; fields["preparationAcknowledged"] = "true"; return fields;
    }
    private static async Task<string> RewritePreparationApproval(IsolatedSaasHost host, OperatorCase selected, string token, Action<JsonObject> change, string? purpose = null)
    {
        using var scope = host.Services.CreateScope();
        var user = (await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByEmailAsync(IsolatedSaasHost.PlatformEmail))!;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(user.Id)));
        var provider = host.Services.GetRequiredService<IDataProtectionProvider>();
        var protector = provider.CreateProtector("IVA.TenantRecovery.PendingRetryPreparationApproval.v1", selected.Id, hash);
        var node = JsonNode.Parse(protector.Unprotect(token))!.AsObject(); change(node);
        return (purpose == null ? protector : provider.CreateProtector(purpose, selected.Id, hash)).Protect(node.ToJsonString());
    }
    private static async Task PreparationOperatorSummary(string name, object result)
    {
        var folder = Path.Combine(FindRepo(), "tmp", "saas-readiness", "preparation-operator"); Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, name + ".json"), JsonSerializer.Serialize(new
        { format = "iva-tenant-preparation-operator-v1", measuredAtUtc = DateTimeOffset.UtcNow, name, result }, new JsonSerializerOptions { WriteIndented = true }));
    }
    private sealed class PreparationOutcomeFailureAudit(AuditInterface inner) : AuditInterface
    {
        public AuditAttempt Begin(OperatorCase selected, string owner, string receipt, string journal) => inner.Begin(selected, owner, receipt, journal);
        public AuditAttempt BeginRetryPreparation(OperatorCase selected, string owner, string receipt, string journal) => inner.BeginRetryPreparation(selected, owner, receipt, journal);
        public AuditRecord Finish(AuditAttempt attempt, string? code, string? archive) => inner.Finish(attempt, code, archive);
        public AuditRecord FinishRetryPreparation(AuditAttempt attempt, string? code, string? archive) => throw new IOException("SYNTHETIC-PRIVATE");
        public AuditRecord Read(string id) => inner.Read(id);
    }
}
