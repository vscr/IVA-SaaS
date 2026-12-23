using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services.Tenancy;

public sealed record PlatformLeadInput(string? Name, string? HotelName, string? Email, string? Phone, int? RoomCount,
    string? Message, bool? Consent, string? ConsentTextVersion, string? SourcePage, DateTimeOffset? SubmittedAt,
    string? IdempotencyKey);

public sealed record PlatformLeadReceipt(Guid Id, bool Duplicate);

public sealed record PlatformLeadPage(List<PlatformLead> Rows, int Total, int Page, int Pages,
    IReadOnlyDictionary<PlatformLeadStatus, int> Counts);

// Tanıtım sitesi iletişim formundan gelen iletişim talepleri (potansiyel müşteriler). Yalnız platform host'unda ve platform sahibine açıktır;
// otel kapsamında (CurrentTenantId dolu) çağrılırsa reddeder. E-posta bildirimi yok: ileride ReceiveAsync sonrasına
// bir outbox kaydı eklenebilir.
public sealed partial class PlatformLeadService(ApplicationDbContext db, TimeProvider? clock = null)
{
    public const int PageSize = 50;
    // Aynı içerik (e-posta + otel + mesaj) bu süre içinde tekrar gelirse yeni kayıt açılmaz.
    public static readonly TimeSpan DuplicateWindow = TimeSpan.FromMinutes(10);
    private TimeProvider Clock => clock ?? TimeProvider.System;

    private void RequirePlatform()
    {
        if (db.CurrentTenantId != Guid.Empty) throw new UnauthorizedAccessException("İletişim talepleri yalnız platforma açıktır.");
    }

    /// <summary>Gövdeyi doğrular ve temizler. Geçersizse <see cref="ArgumentException"/>; mesaj istemciye dönmez.</summary>
    public static PlatformLead Normalize(PlatformLeadInput input)
    {
        var name = Line(input.Name, 2, PlatformLead.NameMax, "name");
        var hotel = Line(input.HotelName, 2, PlatformLead.HotelNameMax, "hotelName");
        var email = Line(input.Email, 3, PlatformLead.EmailMax, "email");
        if (!EmailPattern().IsMatch(email)) throw new ArgumentException("email");
        var phone = Optional(input.Phone, PlatformLead.PhoneMax, "phone");
        if (phone != null && !PhonePattern().IsMatch(phone)) throw new ArgumentException("phone");
        if (input.RoomCount is < 1 or > 10000) throw new ArgumentException("roomCount");
        // Site formu JS'siz gönderimde satır sonlarını "\r\n" (bazı istemcilerde tek "\r") yollar: reddetmeden "\n"e çevrilir.
        var message = Lines(input.Message).Trim();
        if (message.Length is < 1 or > PlatformLead.MessageMax || message.Any(c => char.IsControl(c) && c is not '\n' and not '\t'))
            throw new ArgumentException("message");
        if (input.Consent != true) throw new ArgumentException("consent");
        var version = Optional(input.ConsentTextVersion, PlatformLead.ConsentTextVersionMax, "consentTextVersion");
        var source = Optional(input.SourcePage, PlatformLead.SourcePageMax, "sourcePage");
        var key = Optional(input.IdempotencyKey, PlatformLead.IdempotencyKeyMax, "idempotencyKey");
        if (key != null && !KeyPattern().IsMatch(key)) throw new ArgumentException("idempotencyKey");
        return new PlatformLead
        {
            Name = name, HotelName = hotel, Email = email, Phone = phone, RoomCount = input.RoomCount, Message = message,
            Consent = true, ConsentTextVersion = version, SourcePage = source,
            SubmittedAtUtc = input.SubmittedAt?.UtcDateTime, IdempotencyKey = key,
            ContentHash = Hash(email.ToLowerInvariant() + "\n" + hotel.ToLowerInvariant() + "\n" + message)
        };
    }

    public async Task<PlatformLeadReceipt> ReceiveAsync(PlatformLeadInput input, CancellationToken ct = default)
    {
        RequirePlatform();
        var lead = Normalize(input);
        var now = Clock.GetUtcNow().UtcDateTime;
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        // Aynı içerik eşzamanlı iki kez gelirse ikisi de "yok" görüp iki kayıt açmasın.
        if (db.Database.IsNpgsql())
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})",
                new object[] { AdvisoryLockKey.From("IVA.PlatformLead:" + lead.ContentHash) }, ct);
        var existing = await ExistingAsync(lead, now, ct);
        if (existing != null) return new(existing.Value, true);
        lead.ReceivedAtUtc = now;
        db.PlatformLeads.Add(lead);
        try
        {
            await db.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);
            return new(lead.Id, false);
        }
        catch (DbUpdateException) when (lead.IdempotencyKey != null)
        {
            // Aynı Idempotency-Key farklı içerikle eşzamanlı geldi: benzersiz indeks ikincisini durdurdu.
            if (tx != null) await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            var id = await db.PlatformLeads.AsNoTracking().Where(l => l.IdempotencyKey == lead.IdempotencyKey)
                .Select(l => (Guid?)l.Id).SingleOrDefaultAsync(ct);
            if (id == null) throw;
            return new(id.Value, true);
        }
    }

    private async Task<Guid?> ExistingAsync(PlatformLead lead, DateTime now, CancellationToken ct)
    {
        if (lead.IdempotencyKey != null)
        {
            var byKey = await db.PlatformLeads.AsNoTracking().Where(l => l.IdempotencyKey == lead.IdempotencyKey)
                .Select(l => (Guid?)l.Id).SingleOrDefaultAsync(ct);
            if (byKey != null) return byKey;
        }
        var since = now - DuplicateWindow;
        return await db.PlatformLeads.AsNoTracking()
            .Where(l => l.ContentHash == lead.ContentHash && l.ReceivedAtUtc >= since)
            .OrderByDescending(l => l.ReceivedAtUtc).Select(l => (Guid?)l.Id).FirstOrDefaultAsync(ct);
    }

    public async Task<PlatformLeadPage> ListAsync(PlatformLeadStatus? status, string? query, int page, CancellationToken ct = default)
    {
        RequirePlatform();
        var counts = await db.PlatformLeads.AsNoTracking().GroupBy(l => l.Status)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        var rows = db.PlatformLeads.AsNoTracking();
        if (status != null) rows = rows.Where(l => l.Status == status);
        var q = query?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(q))
            rows = rows.Where(l => l.Name.ToLower().Contains(q) || l.HotelName.ToLower().Contains(q)
                || l.Email.ToLower().Contains(q) || (l.Phone != null && l.Phone.Contains(q)));
        var total = await rows.CountAsync(ct);
        var pages = Math.Max(1, (total + PageSize - 1) / PageSize);
        page = Math.Clamp(page, 1, pages);
        var list = await rows.OrderByDescending(l => l.ReceivedAtUtc).ThenByDescending(l => l.Id)
            .Skip((page - 1) * PageSize).Take(PageSize).ToListAsync(ct);
        return new(list, total, page, pages, counts);
    }

    public async Task<int> CountNewAsync(CancellationToken ct = default)
    {
        RequirePlatform();
        return await db.PlatformLeads.CountAsync(l => l.Status == PlatformLeadStatus.New, ct);
    }

    public async Task<PlatformLead?> GetAsync(Guid id, CancellationToken ct = default)
    {
        RequirePlatform();
        return await db.PlatformLeads.AsNoTracking().SingleOrDefaultAsync(l => l.Id == id, ct);
    }

    public async Task<bool> SetStatusAsync(Guid id, PlatformLeadStatus status, string actorId, CancellationToken ct = default)
    {
        RequirePlatform();
        if (!Enum.IsDefined(status)) throw new ArgumentException("Geçersiz durum.");
        var lead = await db.PlatformLeads.SingleOrDefaultAsync(l => l.Id == id, ct);
        if (lead == null) return false;
        if (lead.Status == status) return true;
        lead.Status = status;
        await TouchAsync(lead, actorId, ct);
        return true;
    }

    public async Task<bool> AddNoteAsync(Guid id, string? text, string actorId, CancellationToken ct = default)
    {
        RequirePlatform();
        var note = Lines(text).Trim();
        if (note.Length is < 1 or > 1000) throw new ArgumentException("Not 1–1000 karakter olmalıdır.");
        var lead = await db.PlatformLeads.SingleOrDefaultAsync(l => l.Id == id, ct);
        if (lead == null) return false;
        var actor = await ActorAsync(actorId, ct);
        var local = TimeZoneInfo.ConvertTimeFromUtc(Clock.GetUtcNow().UtcDateTime, TenantTimeZone.Resolve(null));
        var entry = $"[{local:dd.MM.yyyy HH:mm}] {actor}: {note}";
        var notes = string.IsNullOrEmpty(lead.Notes) ? entry : lead.Notes + "\n\n" + entry;
        if (notes.Length > PlatformLead.NotesMax) throw new ArgumentException("Notlar için yer kalmadı; kayıt başına en fazla 8000 karakter tutulur.");
        lead.Notes = notes;
        await TouchAsync(lead, actorId, ct, actor);
        return true;
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        RequirePlatform();
        return await db.PlatformLeads.Where(l => l.Id == id).ExecuteDeleteAsync(ct) > 0;
    }

    /// <summary>
    /// KVKK saklama süresi (kullanıcı kararı 04.11.2026: 12 ay). Geliş zamanı (ReceivedAtUtc) süreyi aşan kayıtları
    /// notlarıyla birlikte kalıcı olarak siler; silinen sayıyı döner.
    /// </summary>
    public async Task<int> PurgeExpiredAsync(int retentionMonths, CancellationToken ct = default)
    {
        RequirePlatform();
        if (retentionMonths < 1) throw new ArgumentOutOfRangeException(nameof(retentionMonths));
        var cutoff = Clock.GetUtcNow().UtcDateTime.AddMonths(-retentionMonths);
        return await db.PlatformLeads.Where(l => l.ReceivedAtUtc < cutoff).ExecuteDeleteAsync(ct);
    }

    private async Task TouchAsync(PlatformLead lead, string actorId, CancellationToken ct, string? actor = null)
    {
        lead.UpdatedBy = actor ?? await ActorAsync(actorId, ct);
        lead.UpdatedAtUtc = Clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
    }

    private async Task<string> ActorAsync(string id, CancellationToken ct)
    {
        var actor = string.IsNullOrEmpty(id) || id.Length > 450 ? null
            : await db.Users.Where(u => u.Id == id).Select(u => u.Email ?? u.UserName ?? u.Id).SingleOrDefaultAsync(ct);
        if (actor == null) throw new UnauthorizedAccessException("Geçerli işlem kullanıcısı gerekir.");
        return actor.Length > PlatformLead.ActorMax ? actor[..PlatformLead.ActorMax] : actor;
    }

    private static string Line(string? value, int min, int max, string field)
    {
        var text = value?.Trim() ?? "";
        if (text.Length < min || text.Length > max || text.Any(char.IsControl)) throw new ArgumentException(field);
        return text;
    }

    private static string? Optional(string? value, int max, string field)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        if (text.Length > max || text.Any(char.IsControl)) throw new ArgumentException(field);
        return text;
    }

    private static string Lines(string? text) => (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    [GeneratedRegex(@"^[^@\s<>()\[\]\\,;:""]+@[^@\s<>()\[\]\\,;:""]+\.[^@\s<>()\[\]\\,;:"".]{2,}$")]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"^\+?[0-9 ()\-.]{5,30}$")]
    private static partial Regex PhonePattern();

    [GeneratedRegex(@"^[A-Za-z0-9._:\-]{8,100}$")]
    private static partial Regex KeyPattern();
}
