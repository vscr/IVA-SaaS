using System.Data;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services.Tenancy;

public sealed record PlatformCollectionInput(Guid OperationId, long ExpectedSubscriptionRevision,
    DateOnly OccurredOn, decimal Amount, string Currency, PlatformCollectionMethod Method, string Note);
public sealed record PlatformReversalInput(Guid OperationId, Guid EntryId, string Reason);
public sealed record PlatformBillingStatement(decimal Gross, decimal Reversed, decimal Net,
    int TotalRows, int Page, int Pages, List<PlatformCollection> Entries, HashSet<Guid> ReversedIds)
{
    /// <summary>Geri alınmamış son tahsilatın günü (tüm sayfalar); yoksa null.</summary>
    public DateOnly? LastCollectedOn { get; init; }
}

public sealed class PlatformBillingService(ApplicationDbContext db, TimeProvider? clock = null)
{
    private TimeProvider Clock => clock ?? TimeProvider.System;
    public const int PageSize = 50;
    private void RequirePlatform()
    {
        if (db.CurrentTenantId != Guid.Empty) throw new UnauthorizedAccessException("Platform tahsilat defteri yalnız platform sahibine açıktır.");
    }
    private static string CleanNote(string? note)
    {
        note = note?.Trim();
        if (string.IsNullOrEmpty(note) || note.Length > 500) throw new ArgumentException("Açıklama 1–500 karakter olmalıdır.");
        return note;
    }
    private async Task<string> ActorAsync(string id, CancellationToken ct)
    {
        var actor = string.IsNullOrEmpty(id) || id.Length > 450 ? null
            : await db.Users.Where(u => u.Id == id).Select(u => u.Email ?? u.UserName ?? u.Id).SingleOrDefaultAsync(ct);
        return actor ?? throw new UnauthorizedAccessException("Geçerli işlem kullanıcısı gerekir.");
    }
    private async Task<DateOnly> TodayAsync(Guid hotel, CancellationToken ct)
    {
        var timezone = await db.Tenants.Where(t => t.Id == hotel).Select(t => t.TimeZoneId).SingleOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("Otel bulunamadı.");
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(Clock.GetUtcNow(), TenantTimeZone.Resolve(timezone)).DateTime);
    }
    private Task GateAsync(Guid hotel, CancellationToken ct) => db.Database.IsNpgsql()
        ? db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})", new object[] { AdvisoryLockKey.From($"IVA.PlatformBilling:{hotel:N}") }, ct)
        : Task.CompletedTask;

    public async Task<PlatformCollection> CollectAsync(Guid hotel, PlatformCollectionInput input, string actorId, CancellationToken ct = default)
    {
        RequirePlatform();
        if (input.OperationId == Guid.Empty) throw new ArgumentException("İşlem kimliği zorunludur.");
        if (input.Amount <= 0 || input.Amount > 9999999999999999.99m || decimal.Round(input.Amount, 2) != input.Amount)
            throw new ArgumentException("Tutar sıfırdan büyük ve en fazla iki ondalık basamaklı olmalıdır.");
        if (input.Currency != "TRY") throw new ArgumentException("Platform tahsilatları şu aşamada yalnız TL (TRY) olarak kaydedilir.");
        if (!Enum.IsDefined(input.Method)) throw new ArgumentException("Geçersiz tahsilat yöntemi.");
        var note = CleanNote(input.Note);
        var actor = await ActorAsync(actorId, ct);
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        try
        {
            await GateAsync(hotel, ct);
            // Capture the displayed license revision while platform renewal waits for this collection.
            if (db.Database.IsNpgsql())
                await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock_shared({0})",
                    new object[] { AdvisoryLockKey.From($"IVA.Subscription:{hotel:N}") }, ct);
            var previous = await db.PlatformCollections.AsNoTracking().SingleOrDefaultAsync(e => e.HotelId == hotel && e.OperationId == input.OperationId, ct);
            if (previous != null)
            {
                if (previous.ReversalOfId != null || previous.Amount != input.Amount || previous.OccurredOn != input.OccurredOn
                    || previous.SubscriptionRevision != input.ExpectedSubscriptionRevision || previous.Method != input.Method
                    || previous.Currency != input.Currency || previous.Note != note || previous.ActorUserId != actorId)
                    throw new InvalidOperationException("Aynı işlem kimliği farklı bilgilerle kullanılamaz. Sayfayı yenileyin.");
                if (tx != null) await tx.CommitAsync(ct);
                return previous;
            }
            var today = await TodayAsync(hotel, ct);
            if (input.OccurredOn > today) throw new ArgumentException("İleri tarihli tahsilat kaydedilemez.");
            var subscription = await db.TenantSubscriptions.AsNoTracking().SingleOrDefaultAsync(s => s.HotelId == hotel, ct)
                ?? throw new InvalidOperationException("Tahsilat kaydetmeden önce lisans tanımlayın.");
            if (subscription.Revision != input.ExpectedSubscriptionRevision)
                throw new InvalidOperationException("Lisans değişmiş. Güncel dönem için sayfayı yenileyin.");
            var entry = new PlatformCollection { HotelId = hotel, OperationId = input.OperationId, SubscriptionRevision = subscription.Revision,
                OccurredOn = input.OccurredOn, Amount = input.Amount, Currency = input.Currency, Method = input.Method, Note = note,
                ActorUserId = actorId, ActorName = actor, CreatedAtUtc = Clock.GetUtcNow().UtcDateTime };
            db.PlatformCollections.Add(entry);
            await db.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);
            return entry;
        }
        catch { if (tx != null) await tx.RollbackAsync(CancellationToken.None); db.ChangeTracker.Clear(); throw; }
    }

    public async Task<PlatformCollection> ReverseAsync(Guid hotel, PlatformReversalInput input, string actorId, CancellationToken ct = default)
    {
        RequirePlatform();
        if (input.OperationId == Guid.Empty || input.EntryId == Guid.Empty) throw new ArgumentException("İşlem ve tahsilat kimliği zorunludur.");
        var reason = CleanNote(input.Reason); var actor = await ActorAsync(actorId, ct);
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        try
        {
            await GateAsync(hotel, ct);
            var previous = await db.PlatformCollections.AsNoTracking().SingleOrDefaultAsync(e => e.HotelId == hotel && e.OperationId == input.OperationId, ct);
            if (previous != null)
            {
                if (previous.ReversalOfId != input.EntryId || previous.Note != reason || previous.ActorUserId != actorId)
                    throw new InvalidOperationException("Aynı işlem kimliği farklı bilgilerle kullanılamaz. Sayfayı yenileyin.");
                if (tx != null) await tx.CommitAsync(ct);
                return previous;
            }
            var original = await db.PlatformCollections.AsNoTracking().SingleOrDefaultAsync(e => e.HotelId == hotel && e.Id == input.EntryId, ct)
                ?? throw new InvalidOperationException("Tahsilat bulunamadı.");
            if (original.ReversalOfId != null) throw new InvalidOperationException("Ters kayıt tekrar geri alınamaz.");
            if (await db.PlatformCollections.AnyAsync(e => e.HotelId == hotel && e.ReversalOfId == original.Id, ct))
                throw new InvalidOperationException("Bu tahsilat zaten geri alınmış.");
            var entry = new PlatformCollection { HotelId = hotel, OperationId = input.OperationId, SubscriptionRevision = original.SubscriptionRevision,
                OccurredOn = await TodayAsync(hotel, ct), Amount = -original.Amount, Currency = original.Currency, Method = original.Method,
                Note = reason, ReversalOfId = original.Id, ActorUserId = actorId, ActorName = actor, CreatedAtUtc = Clock.GetUtcNow().UtcDateTime };
            db.PlatformCollections.Add(entry); await db.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);
            return entry;
        }
        catch { if (tx != null) await tx.RollbackAsync(CancellationToken.None); db.ChangeTracker.Clear(); throw; }
    }

    public async Task<PlatformBillingStatement> StatementAsync(Guid hotel, int page = 1, CancellationToken ct = default)
    {
        RequirePlatform();
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct) : null;
        var rows = db.PlatformCollections.AsNoTracking().Where(e => e.HotelId == hotel);
        var count = await rows.CountAsync(ct); var pages = Math.Max(1, (int)Math.Ceiling(count / (double)PageSize)); page = Math.Clamp(page, 1, pages);
        var gross = await rows.Where(e => e.Amount > 0).SumAsync(e => (decimal?)e.Amount, ct) ?? 0;
        var reversed = -(await rows.Where(e => e.Amount < 0).SumAsync(e => (decimal?)e.Amount, ct) ?? 0);
        var entries = await rows.OrderByDescending(e => e.CreatedAtUtc).ThenByDescending(e => e.Id).Skip((page - 1) * PageSize).Take(PageSize).ToListAsync(ct);
        var ids = entries.Select(e => e.Id).ToArray();
        var reversedIds = await rows.Where(e => e.ReversalOfId != null && ids.Contains(e.ReversalOfId.Value)).Select(e => e.ReversalOfId!.Value).ToListAsync(ct);
        var lastCollected = await rows.Where(e => e.Amount > 0
                && !db.PlatformCollections.Any(r => r.HotelId == hotel && r.ReversalOfId == e.Id))
            .MaxAsync(e => (DateOnly?)e.OccurredOn, ct);
        if (tx != null) await tx.CommitAsync(ct);
        return new(gross, reversed, gross - reversed, count, page, pages, entries, reversedIds.ToHashSet()) { LastCollectedOn = lastCollected };
    }

    public static void ValidateWrites(ApplicationDbContext db)
    {
        // Tenant validation already detected changes. Do not trigger another relationship-fixup pass here.
        var detect = db.ChangeTracker.AutoDetectChangesEnabled;
        try
        {
            db.ChangeTracker.AutoDetectChangesEnabled = false;
            foreach (var entry in db.ChangeTracker.Entries<PlatformCollection>())
            {
                if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted)) continue;
                if (db.CurrentTenantId != Guid.Empty) throw new UnauthorizedAccessException("Otel kapsamından platform tahsilatı yazılamaz.");
                if (entry.State != EntityState.Added) throw new InvalidOperationException("Platform tahsilatları değiştirilemez/silinemez; nedenli ters kayıt ekleyin.");
            }
        }
        finally { db.ChangeTracker.AutoDetectChangesEnabled = detect; }
    }
}
