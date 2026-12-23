extern alias WebHost;

using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Infrastructure.Services.Recovery;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;
using AuditInterface = WebHost::IVA.HotelManagement.Web.Services.ITenantRecoveryOperatorAudit;
using Audit = WebHost::IVA.HotelManagement.Web.Services.TenantRecoveryOperatorAudit;
using AuditAttempt = WebHost::IVA.HotelManagement.Web.Services.TenantRecoveryAuditAttempt;
using AuditRecord = WebHost::IVA.HotelManagement.Web.Services.TenantRecoveryAuditRecord;
using OperatorCase = WebHost::IVA.HotelManagement.Web.Services.TenantRecoveryOperatorCase;
using OperatorOptions = WebHost::IVA.HotelManagement.Web.Services.TenantRecoveryOperatorOptions;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantRecoveryExportTests
{
    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("completed")]
    [InlineData("changed-row")]
    [InlineData("missing-storage")]
    [InlineData("outcome-failure")]
    public async Task OperatorAuditHttpRecordsDecisionAndOutcomeOrStopsWithoutClaimingSuccess(string scenario)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = await PendingCompletion(exporter, package, target);
        var selected = await CompletionCase(package, target);
        await using var host = await CompletionHost(selected, services =>
        {
            if (scenario == "outcome-failure") services.AddScoped<AuditInterface>(sp => new OutcomeFailureAudit(ActivatorUtilities.CreateInstance<Audit>(sp)));
        });
        using var owner = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(owner, IsolatedSaasHost.PlatformEmail);
        var approval = await CompletionApproval(owner, selected);
        var auditRoot = host.Services.GetRequiredService<IOptions<OperatorOptions>>().Value.AuditRoot;
        Assert.Empty(Directory.GetFiles(auditRoot)); // inspection/approval does not write audit evidence
        if (scenario == "missing-storage") Directory.Delete(auditRoot);
        if (scenario == "changed-row") await target.Db.Database.ExecuteSqlRawAsync("UPDATE \"Rooms\" SET \"Name\"='SYNTHETIC-PRIVATE' WHERE \"TenantId\"={0}", source.A);
        var before = await EvidenceDigests(source, target); var hostData = await OperatorHostDigest(host);
        var original = FilesDigest(Path.GetDirectoryName(JournalPath(target))!);
        using var response = await IsolatedSaasHost.PostAsync(owner, "/Platform/Recovery", "/Platform/Recovery/CompletePendingFinalization", CompletionFields(selected.Id, approval));
        Assert.Equal(scenario == "completed" ? HttpStatusCode.OK : HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Equal(scenario == "completed", html.Contains("data-check=\"completion\""));
        Assert.DoesNotContain(target.Root, html); Assert.DoesNotContain(selected.ConnectionString, html); Assert.DoesNotContain(approval, html);
        Assert.DoesNotContain("SYNTHETIC-PRIVATE", html);
        var match = Regex.Match(html, "/Platform/Recovery/Audit/([0-9a-f]{32})");
        if (scenario == "missing-storage")
        {
            Assert.Contains("RECOVERY_OPERATOR_AUDIT_UNAVAILABLE", html); Assert.False(match.Success);
            Assert.False(Directory.Exists(auditRoot)); Assert.Equal(before, await EvidenceDigests(source, target));
        }
        else
        {
            Assert.True(match.Success); var id = match.Groups[1].Value;
            var auditPath = "/Platform/Recovery/Audit/" + id;
            using var auditReply = await owner.GetAsync(auditPath);
            Assert.Equal(HttpStatusCode.OK, auditReply.StatusCode); Assert.True(auditReply.Headers.CacheControl?.NoStore);
            var auditHtml = WebUtility.HtmlDecode(await auditReply.Content.ReadAsStringAsync());
            var expectedStatus = scenario == "completed" ? "Tamamlandı" : scenario == "outcome-failure" ? "Sonuç bilinmiyor; inceleme gerekli" : "İnceleme gerekli";
            Assert.Contains("data-check=\"audit-status\">" + expectedStatus, auditHtml);
            Assert.DoesNotContain(target.Root, auditHtml); Assert.DoesNotContain(selected.ConnectionString, auditHtml); Assert.DoesNotContain(approval, auditHtml);
            Assert.DoesNotContain("SYNTHETIC-PRIVATE", auditHtml);
            using var scope = host.Services.CreateScope();
            var reader = scope.ServiceProvider.GetRequiredService<AuditInterface>();
            var record = reader.Read(id);
            Assert.Equal(selected.Id, record.CaseId); Assert.Equal(selected.TenantId, record.TenantId);
            Assert.Equal(reviewed.ReceiptSha256, record.ReceiptSha256); Assert.Equal(reviewed.JournalSha256, record.JournalSha256);
            Assert.Equal(scenario == "completed" ? "Completed" : scenario == "outcome-failure" ? "PendingReview" : "ReviewRequired", record.Status);
            Assert.Equal(scenario == "outcome-failure" ? 1 : 2, Directory.GetFiles(auditRoot).Length);
            var auditBefore = FilesDigest(auditRoot);
            using var anonymous = host.Client(IsolatedSaasHost.PlatformHost);
            using var denied = await anonymous.GetAsync(auditPath); Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
            using var foreign = host.Client("unknown.localhost");
            using var outside = await foreign.GetAsync(auditPath); Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);
            Assert.Equal(auditBefore, FilesDigest(auditRoot));
            if (scenario == "completed")
            {
                host.Services.GetRequiredService<IOptions<OperatorOptions>>().Value.Cases.Clear();
                using var history = await owner.GetAsync(auditPath); Assert.Equal(HttpStatusCode.OK, history.StatusCode);
                Assert.Contains("data-check=\"audit-status\">Tamamlandı", WebUtility.HtmlDecode(await history.Content.ReadAsStringAsync()));
                Assert.Equal(auditBefore, FilesDigest(auditRoot));
            }
        }
        var after = await EvidenceDigests(source, target);
        for (var i = 0; i < before.Length; i++) if (i != 5 || scenario is "changed-row" or "missing-storage") Assert.Equal(before[i], after[i]);
        Assert.Equal(hostData, await OperatorHostDigest(host));
        if (scenario is "completed" or "outcome-failure")
        {
            Assert.Equal(original, FilesDigest(Path.Combine(target.Work, reviewed.ArchiveId)));
            Assert.Equal(TenantRecoveryEvidenceState.CompletedArchiveVerified, (await ReadEvidence(exporter, package, target, reviewed.ArchiveId)).State);
            await AssertRetriedContent(source, target, exporter, package);
            Assert.Equal(after, await EvidenceDigests(source, target));
        }
        var folder = Path.Combine(FindRepo(), "tmp", "saas-readiness", "operator-audit"); Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, scenario + ".json"), JsonSerializer.Serialize(new
        {
            format = "iva-operator-audit-http-v1", measuredAtUtc = DateTime.UtcNow, scenario,
            syntheticDataOnly = true, realCookiesMvcAntiforgery = true, completionHttp = (int)response.StatusCode,
            auditIntentCreated = scenario != "missing-storage", auditOutcomeCreated = scenario is "completed" or "changed-row",
            completionSuccessShown = scenario == "completed", originalRecoveryDecisionPreserved = true,
            sourceTargetOtherTenantIdentitySequencesUploadsAndKeysUnchanged = true, panelDatabaseUnchanged = true,
            anonymousAndForeignHostCannotReadAudit = scenario != "missing-storage", secretsPathsAndGuestDataAbsentFromResponse = true,
            businessTables = 57, businessRows = 17, files = 2, persistentAuditConfigured = true,
            platformDatabaseOrSchemaChanged = false, automaticResumeImplemented = false, tenantActivated = false, productionAccepted = false
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private sealed class OutcomeFailureAudit(AuditInterface inner) : AuditInterface
    {
        public AuditAttempt Begin(OperatorCase selected, string owner, string receipt, string journal) => inner.Begin(selected, owner, receipt, journal);
        public AuditRecord Finish(AuditAttempt attempt, string? code, string? archive) => throw new IOException("SYNTHETIC-PRIVATE");
        public AuditRecord Read(string id) => inner.Read(id);
    }
}
