using System.Globalization;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services.Tenancy;

public sealed record ReleaseSchema(int Count, string? Last);

// IsRetry: kurulum canlı sürüm değişmeden durmuş (Failed) satırın yeniden onayı ("Yeniden dene").
public sealed record ReleaseDecision(bool CanInstall, bool RequiresRollbackConfirmation, string? Reason, bool IsRetry = false);

public sealed record ReleaseRow(ReleaseCandidate Candidate, ReleaseDecision Decision);

public sealed record ReleaseOverview(string? LiveCommit, ReleaseCandidate? Live, ReleaseSchema? Schema,
    ReleaseCandidate? Active, IReadOnlyList<ReleaseRow> Rows);

public enum ReleaseApprovalOutcome { Approved, NotFound, NotAllowed, RollbackTextRequired, Busy }

public sealed record ReleaseApprovalResult(ReleaseApprovalOutcome Outcome, string Message, bool Retry = false);

// "Yayınlar" ekranı (yarı otomatik kurulum, kullanıcı kararı 08.11.2026). Web uygulaması GitHub'a bağlanmaz: satırları
// sunucudaki ajan yazar, burada yalnız okunur ve platform sahibinin onayıyla Available → Approved yapılır.
// Onaylanabilen: Available ve Superseded (daha yeni sürüm kurulduğu için geride kalan; paketi GitHub'da durdukça geri dönüş adayı)
// ve canlı sürüm değişmeden duran Failed satırı ("Yeniden dene", 16.11.2026: gece yedeğiyle çakışan bakım yedeği).
// Kurallar: testlerin hepsi geçmiş, yeni migration yok ve şema canlıyla aynı, canlıdaki sürüm değil, aynı anda tek
// onaylı/kuruluyor satırı; canlıdan eski commit yalnız "eski sürüme dön" yazılarak onaylanır.
public sealed class ReleaseCandidateService(ApplicationDbContext db, TimeProvider? clock = null)
{
    public const string RollbackPhrase = "eski sürüme dön";
    // Ajanla sözleşme (deploy-agent.py LIVE_UNCHANGED): /opt/iva/current değişmeden duran her hatanın mesajı bununla
    // ve noktayla biter; geçişten sonraki hatalarda (geri dönüş, dönüş de sağlıksız) hiç geçmez.
    public const string LiveUnchangedMarker = "canlı sürüm değişmedi";
    public const int ListLimit = 100;
    // Onayları sıraya koyan sabit advisory lock anahtarı (yalnız bu servis kullanır).
    private const long ApprovalLock = 731426189220311;
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");
    private TimeProvider Clock => clock ?? TimeProvider.System;

    private void RequirePlatform()
    {
        if (db.CurrentTenantId != Guid.Empty) throw new UnauthorizedAccessException("Yayınlar yalnız platforma açıktır.");
    }

    public static bool IsActive(ReleaseCandidateStatus status) =>
        status is ReleaseCandidateStatus.Approved or ReleaseCandidateStatus.Installing;

    /// <summary>Onaylanabilir durumlar: yeni gelen ve daha yeni bir sürüm kurulduğu için geride kalan (geri dönüş adayı).</summary>
    public static bool IsApprovable(ReleaseCandidateStatus status) =>
        status is ReleaseCandidateStatus.Available or ReleaseCandidateStatus.Superseded;

    /// <summary>
    /// Kurulumdan önce duran (canlı sürüm değişmemiş) Failed satırı yeniden onaylanabilir. İki kanıttan biri gerekir:
    /// ajan satırı hiç kuruluma almamış (StartedAtUtc boş: indirme/doğrulama sırasında durmuş) ya da sonuç mesajı ajanın
    /// "canlı sürüm değişmedi." işaretiyle bitiyor. Geri alınan (RolledBack), reddedilen, yarım kalan ("kesildi") ve
    /// geçişten sonra duran kurulumlar yeniden denenmez; Manager bakar.
    /// </summary>
    public static bool IsRetryable(ReleaseCandidate candidate) =>
        candidate.Status == ReleaseCandidateStatus.Failed
        && (candidate.StartedAtUtc == null
            || (candidate.ResultMessage?.TrimEnd().EndsWith(LiveUnchangedMarker + ".", StringComparison.Ordinal) ?? false));

    public static bool IsApprovable(ReleaseCandidate candidate) => IsApprovable(candidate.Status) || IsRetryable(candidate);

    public static bool RollbackTextMatches(string? text) =>
        text != null && string.Compare(text.Trim(), RollbackPhrase, Turkish, CompareOptions.IgnoreCase) == 0;

    /// <summary>Canlı sürümün satırı; yoksa en son kurulan. Eski sürüm karşılaştırmasının dayanağıdır.</summary>
    public static ReleaseCandidate? Reference(IEnumerable<ReleaseCandidate> rows, string? liveCommit) =>
        rows.FirstOrDefault(r => liveCommit != null && r.CommitSha == liveCommit)
        ?? rows.Where(r => r.Status == ReleaseCandidateStatus.Installed).OrderByDescending(r => r.FinishedAtUtc).FirstOrDefault();

    public static ReleaseDecision Decide(ReleaseCandidate candidate, string? liveCommit, ReleaseCandidate? reference,
        ReleaseSchema? schema, bool anotherActive)
    {
        if (candidate.Status == ReleaseCandidateStatus.Failed && !IsRetryable(candidate))
            return new(false, false, "Kurulum canlı sürüm değiştikten sonra durdu ya da durumu bilinmiyor; yeniden denenemez — Manager kontrol etmeli.");
        if (!IsApprovable(candidate)) return new(false, false, null);
        var retry = IsRetryable(candidate);
        if (candidate.TestsTotal < 1 || candidate.TestsPassed != candidate.TestsTotal)
            return new(false, false, "Testlerin hepsi geçmedi; bu sürüm kurulamaz.");
        if (candidate.HasNewMigrations) return new(false, false, "Veritabanı değişikliği var — Manager kuracak.");
        if (schema == null) return new(false, false, "Canlı veritabanı şeması okunamadı.");
        if (candidate.MigrationCount != schema.Count || !string.Equals(candidate.LastMigration, schema.Last, StringComparison.Ordinal))
            return new(false, false, "Veritabanı şeması canlıdan farklı — Manager kuracak.");
        if (liveCommit != null && candidate.CommitSha == liveCommit) return new(false, false, "Bu sürüm zaten canlıda.");
        if (anotherActive) return new(false, false, "Başka bir sürüm onaylı ya da kuruluyor; önce o bitmeli.");
        var older = reference != null && reference.Id != candidate.Id && candidate.CommittedAtUtc < reference.CommittedAtUtc;
        return new(true, older, null, retry);
    }

    public async Task<ReleaseSchema?> ReadSchemaAsync(CancellationToken ct = default)
    {
        try
        {
            var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToList();
            return new ReleaseSchema(applied.Count, applied.Count > 0 ? applied[^1] : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    public async Task<ReleaseOverview> ListAsync(string? liveCommit, CancellationToken ct = default)
    {
        RequirePlatform();
        var rows = await db.ReleaseCandidates.AsNoTracking()
            .OrderByDescending(r => r.CommittedAtUtc).ThenByDescending(r => r.DiscoveredAtUtc).Take(ListLimit).ToListAsync(ct);
        var live = liveCommit == null ? null : rows.FirstOrDefault(r => r.CommitSha == liveCommit)
            ?? await db.ReleaseCandidates.AsNoTracking().FirstOrDefaultAsync(r => r.CommitSha == liveCommit, ct);
        var active = rows.FirstOrDefault(r => IsActive(r.Status))
            ?? await db.ReleaseCandidates.AsNoTracking().FirstOrDefaultAsync(r =>
                r.Status == ReleaseCandidateStatus.Approved || r.Status == ReleaseCandidateStatus.Installing, ct);
        var schema = await ReadSchemaAsync(ct);
        var reference = live ?? Reference(rows, liveCommit);
        var result = rows.Select(r => new ReleaseRow(r, Decide(r, liveCommit, reference, schema, active != null && active.Id != r.Id))).ToList();
        return new ReleaseOverview(liveCommit, live, schema, active, result);
    }

    public async Task<ReleaseApprovalResult> ApproveAsync(Guid id, string? liveCommit, string actorId, string? actorName,
        string? rollbackText, CancellationToken ct = default)
    {
        RequirePlatform();
        if (string.IsNullOrWhiteSpace(actorId)) throw new ArgumentException("actor");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Onaylar sıraya girer: "tek etkin kurulum" kontrolü ile yazım arasında başka onay araya giremez.
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})", [ApprovalLock], ct);
        var candidate = await db.ReleaseCandidates.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
        if (candidate == null) return new(ReleaseApprovalOutcome.NotFound, "Sürüm bulunamadı.");
        var anotherActive = await db.ReleaseCandidates.AnyAsync(r => r.Id != id
            && (r.Status == ReleaseCandidateStatus.Approved || r.Status == ReleaseCandidateStatus.Installing), ct);
        var reference = (liveCommit == null ? null
                : await db.ReleaseCandidates.AsNoTracking().FirstOrDefaultAsync(r => r.CommitSha == liveCommit, ct))
            ?? await db.ReleaseCandidates.AsNoTracking().Where(r => r.Status == ReleaseCandidateStatus.Installed)
                .OrderByDescending(r => r.FinishedAtUtc).FirstOrDefaultAsync(ct);
        var decision = Decide(candidate, liveCommit, reference, await ReadSchemaAsync(ct), anotherActive);
        if (!decision.CanInstall)
            return new(ReleaseApprovalOutcome.NotAllowed, decision.Reason ?? "Bu sürüm şu an onaylanamaz.");
        if (decision.RequiresRollbackConfirmation && !RollbackTextMatches(rollbackText))
            return new(ReleaseApprovalOutcome.RollbackTextRequired,
                $"Bu commit canlıdakinden eski. Geri dönmek için onay kutusuna \"{RollbackPhrase}\" yazın.");
        var now = Clock.GetUtcNow().UtcDateTime;
        var retry = decision.IsRetry;
        var seen = candidate.UpdatedAtUtc;
        var name = string.IsNullOrWhiteSpace(actorName) ? null : actorName.Trim()[..Math.Min(actorName.Trim().Length, ReleaseCandidate.ActorMax)];
        // Ajan aynı anda satırı değiştirdiyse (ör. süresi doldu) hiçbir satır güncellenmez. Yeniden denenen Failed satırı
        // yalnız okunduğu hâliyle (UpdatedAtUtc aynı) onaylanır. Önceki denemenin başlama/bitiş zamanı silinir: StartedAtUtc
        // yeniden yalnız ajan kuruluma aldığında dolar (IsRetryable'ın ilk kanıtı).
        var updated = await db.ReleaseCandidates.Where(r => r.Id == id
                && (r.Status == ReleaseCandidateStatus.Available || r.Status == ReleaseCandidateStatus.Superseded
                    || (retry && r.Status == ReleaseCandidateStatus.Failed && r.UpdatedAtUtc == seen)))
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, ReleaseCandidateStatus.Approved)
                .SetProperty(r => r.ApprovedByUserId, actorId)
                .SetProperty(r => r.ApprovedByName, name)
                .SetProperty(r => r.ApprovedAtUtc, now)
                .SetProperty(r => r.RollbackConfirmed, decision.RequiresRollbackConfirmation)
                .SetProperty(r => r.ResultMessage, (string?)null)
                .SetProperty(r => r.StartedAtUtc, (DateTime?)null)
                .SetProperty(r => r.FinishedAtUtc, (DateTime?)null)
                .SetProperty(r => r.UpdatedAtUtc, now), ct);
        if (updated != 1) return new(ReleaseApprovalOutcome.Busy, "Sürümün durumu değişti; sayfayı yenileyip tekrar deneyin.");
        await tx.CommitAsync(ct);
        var what = retry ? "yeniden denemesi onaylandı" : "onaylandı";
        return new(ReleaseApprovalOutcome.Approved, decision.RequiresRollbackConfirmation
            ? $"{Short(candidate.CommitSha)} {what} (eski sürüme dönüş). Sunucu birkaç dakika içinde kuracak."
            : $"{Short(candidate.CommitSha)} {what}. Sunucu birkaç dakika içinde kuracak.", retry);
    }

    /// <summary>Henüz kurulmaya başlanmamış onayı geri alır (Approved → Available).</summary>
    public async Task<bool> CancelApprovalAsync(Guid id, string? actorName, CancellationToken ct = default)
    {
        RequirePlatform();
        var now = Clock.GetUtcNow().UtcDateTime;
        var note = "Onay geri alındı" + (string.IsNullOrWhiteSpace(actorName) ? "." : $" ({actorName.Trim()}).");
        if (note.Length > ReleaseCandidate.ResultMessageMax) note = note[..ReleaseCandidate.ResultMessageMax];
        return await db.ReleaseCandidates.Where(r => r.Id == id && r.Status == ReleaseCandidateStatus.Approved)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, ReleaseCandidateStatus.Available)
                .SetProperty(r => r.ApprovedByUserId, (string?)null)
                .SetProperty(r => r.ApprovedByName, (string?)null)
                .SetProperty(r => r.ApprovedAtUtc, (DateTime?)null)
                .SetProperty(r => r.RollbackConfirmed, false)
                .SetProperty(r => r.ResultMessage, note)
                .SetProperty(r => r.UpdatedAtUtc, now), ct) == 1;
    }

    public static string Short(string sha) => sha.Length >= 7 ? sha[..7] : sha;
}
