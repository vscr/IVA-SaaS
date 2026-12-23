using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace IVA.HotelManagement.Web.Services;

public sealed record TenantPersonnelMember(string UserId, string FullName, string Email, TenantRole Role, bool IsActive);

/// <summary>Silme sonucu: üyelik kaldırıldı; hesap başka otelde kullanılmıyorsa girişe kapatıldı.</summary>
public sealed record TenantPersonnelRemoval(string FullName, bool AccountClosed);

// Memberships belong to the resolved hotel. Identity accounts can be shared across hotels, so
// personnel changes never edit an existing account or its global Identity roles/password.
public sealed class TenantPersonnelService(ApplicationDbContext db, UserManager<ApplicationUser> users, ITenantContext tenant,
    ILogger<TenantPersonnelService>? logger = null, IVA.HotelManagement.Web.Platform.PlatformAuthorization? platform = null)
{
    /// <summary>Girişe kapatılan hesabın e-posta/kullanıcı adı alan adı (gerçek posta almaz, RFC 2606).</summary>
    public const string ClosedAccountDomain = "personel-silindi.invalid";

    public async Task<IReadOnlyList<TenantPersonnelMember>> ListAsync(CancellationToken ct = default)
    {
        await EnsureOwnerAsync(tenant.UserId ?? string.Empty, ct);
        return await db.TenantMemberships.AsNoTracking()
            .Where(m => m.TenantId == tenant.Tenant.Id && m.Role != TenantRole.Agency)
            .OrderBy(m => m.Role).ThenBy(m => m.User.FullName)
            .Select(m => new TenantPersonnelMember(m.UserId, m.User.FullName,
                m.User.Email ?? string.Empty, m.Role, m.IsActive))
            .ToListAsync(ct);
    }

    public async Task AddAsync(string actorId, string fullName, string email, string? newPassword,
        TenantRole role, bool linkExistingAccount, CancellationToken ct = default)
    {
        await EnsureOwnerAsync(actorId, ct);
        EnsurePersonnelRole(role);
        email = (email ?? string.Empty).Trim();
        fullName = (fullName ?? string.Empty).Trim();
        if (email.Length == 0 || fullName.Length is < 1 or > 100)
            throw new ArgumentException("Geçerli e-posta ve en fazla 100 karakterlik ad soyad gereklidir.");

        var existing = await users.FindByEmailAsync(email);
        if (existing != null)
        {
            if (!linkExistingAccount || !string.IsNullOrEmpty(newPassword))
                throw new InvalidOperationException("Bu e-posta için hesap zaten var. Mevcut hesabı bağlamayı açıkça seçin ve şifre alanını boş bırakın.");
            if (await db.TenantMemberships.AnyAsync(m => m.TenantId == tenant.Tenant.Id && m.UserId == existing.Id, ct))
                throw new InvalidOperationException("Bu kullanıcı zaten otelin üyesi. Rol veya etkinlik durumunu mevcut satırdan değiştirin.");
        }
        else if (linkExistingAccount)
            throw new InvalidOperationException("Bağlanacak mevcut hesap bulunamadı.");
        else if (string.IsNullOrWhiteSpace(newPassword))
            throw new ArgumentException("Yeni hesap için şifre gereklidir.");

        // Identity's user insert and the membership insert commit together. A failed membership
        // cannot strand a newly created login outside any hotel.
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        try
        {
            // A platform Owner transfer removes this row. Lock it through the user + membership
            // transaction so either this Add commits first or the revoked Owner is refused.
            await EnsureOwnerForAddAsync(actorId, ct);
            var user = existing;
            if (user is null)
            {
                user = new ApplicationUser { UserName = email, Email = email, FullName = fullName };
                var created = await users.CreateAsync(user, newPassword!);
                if (!created.Succeeded)
                    throw new InvalidOperationException(string.Join(" ", created.Errors.Select(e => e.Description)));
            }

            db.TenantMemberships.Add(new TenantMembership
            {
                TenantId = tenant.Tenant.Id, UserId = user.Id, Role = role, IsActive = true
            });
            await db.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);
        }
        catch (DbUpdateException)
        {
            if (tx != null) await tx.RollbackAsync(CancellationToken.None);
            throw new InvalidOperationException("Personel eklenemedi. Hesap veya üyelik eşzamanlı değiştirilmiş olabilir.");
        }
    }

    public async Task SetRoleAsync(string actorId, string userId, TenantRole role, CancellationToken ct = default)
    {
        await EnsureOwnerAsync(actorId, ct);
        EnsurePersonnelRole(role);
        if (string.IsNullOrEmpty(userId) || userId == actorId)
            throw new InvalidOperationException("Kendi üyeliğinizi bu ekrandan değiştiremezsiniz.");
        var changed = await MutablePersonnel(actorId, userId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(m => m.Role, role), ct);
        if (changed != 1) throw new InvalidOperationException("Personel üyeliği bulunamadı veya rolü değişti.");
    }

    public async Task SetActiveAsync(string actorId, string userId, bool active, CancellationToken ct = default)
    {
        await EnsureOwnerAsync(actorId, ct);
        if (string.IsNullOrEmpty(userId) || userId == actorId)
            throw new InvalidOperationException("Kendi üyeliğinizi bu ekrandan değiştiremezsiniz.");
        var changed = await MutablePersonnel(actorId, userId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(m => m.IsActive, active), ct);
        if (changed != 1) throw new InvalidOperationException("Personel üyeliği bulunamadı veya rolü değişti.");
    }

    /// <summary>
    /// Personeli otelden siler (16.11.2026). Kurallar: yalnız otel sahibi; kendini ve sahibi silemez (sahip her otelde tektir ve
    /// tam yetkilidir, bu yüzden "son tam yetkili" her zaman kalır); yalnız Yönetici/Personel üyeliği silinir.
    /// Veri modeli: geçmiş kayıtlar kullanıcıya yabancı anahtarla bağlı değildir (değişiklik geçmişi ve giderler adı metin olarak
    /// tutar), bu yüzden bu otelin üyelik satırı gerçekten silinir; oturum bir sonraki istekte düşer (TenantAuthentication).
    /// Hesap başka otellerde de kullanılıyorsa dokunulmaz. Hiçbir otelde üyeliği kalmayan hesap silinmez (eski kayıtlardaki
    /// kullanıcı kimliği boşa düşmesin) ama girişe kapatılır: kalıcı kilit, şifre ve güvenlik damgası yenilenir, e-posta/kullanıcı
    /// adı anonimleşir (aynı e-posta ile yeniden personel eklenebilir); ad soyad geçmiş için kalır. Platform sahibi ve
    /// genel Identity rolü olan hesaplar (eski tek otel yöneticisi gibi) yalnız üyelikten çıkarılır.
    /// </summary>
    public async Task<TenantPersonnelRemoval> RemoveAsync(string actorId, string userId, CancellationToken ct = default)
    {
        await EnsureOwnerAsync(actorId, ct);
        if (string.IsNullOrEmpty(userId) || userId == actorId)
            throw new InvalidOperationException("Kendi üyeliğinizi silemezsiniz.");

        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        var target = await MutablePersonnel(actorId, userId).AsNoTracking()
            .Select(m => new { m.Role, m.User.FullName }).SingleOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("Personel üyeliği bulunamadı. Otel sahibi silinemez.");
        var removed = db.Database.IsRelational()
            ? await MutablePersonnel(actorId, userId).ExecuteDeleteAsync(ct)
            : await RemoveTrackedAsync(actorId, userId, ct);
        if (removed != 1) throw new InvalidOperationException("Personel üyeliği bulunamadı veya rolü değişti.");

        var accountClosed = false;
        if (!await db.TenantMemberships.AsNoTracking().AnyAsync(m => m.UserId == userId, ct)
            && await users.FindByIdAsync(userId) is { } account
            && platform?.IsConfiguredOwner(account) != true
            && (!users.SupportsUserRole || (await users.GetRolesAsync(account)).Count == 0))
        {
            account.UserName = account.Email = $"{account.Id}@{ClosedAccountDomain}";
            account.EmailConfirmed = false;
            account.PasswordHash = null;
            account.LockoutEnabled = true;
            account.LockoutEnd = DateTimeOffset.MaxValue;
            var closed = await users.UpdateSecurityStampAsync(account);
            if (!closed.Succeeded)
                throw new InvalidOperationException("Personel hesabı kapatılamadı: " + string.Join(" ", closed.Errors.Select(e => e.Description)));
            accountClosed = true;
        }
        if (tx != null) await tx.CommitAsync(ct);

        // Denetim izi: aktör, otel, silinen kullanıcı kimliği ve rolü (e-posta ya da ad günlüğe yazılmaz).
        (logger ?? NullLogger<TenantPersonnelService>.Instance).LogInformation(
            "Personel silindi. TenantId={TenantId}, UserId={UserId}, Role={Role}, AccountClosed={AccountClosed}, ActorId={ActorId}",
            tenant.Tenant.Id, userId, target.Role, accountClosed, actorId);
        return new TenantPersonnelRemoval(target.FullName, accountClosed);
    }

    // EF InMemory (birim testleri) toplu silmeyi desteklemez; aynı koşulla izlenen satır silinir.
    private async Task<int> RemoveTrackedAsync(string actorId, string userId, CancellationToken ct)
    {
        var rows = await MutablePersonnel(actorId, userId).ToListAsync(ct);
        db.TenantMemberships.RemoveRange(rows);
        await db.SaveChangesAsync(ct);
        return rows.Count;
    }

    private async Task EnsureOwnerAsync(string actorId, CancellationToken ct)
    {
        if (!tenant.IsResolved || tenant.Role != TenantRole.Owner || tenant.UserId != actorId
            || string.IsNullOrEmpty(actorId)
            || !await db.TenantMemberships.AsNoTracking().AnyAsync(m => m.TenantId == tenant.Tenant.Id
                && m.UserId == actorId && m.Role == TenantRole.Owner && m.IsActive && m.Tenant.IsActive, ct))
            throw new UnauthorizedAccessException("Bu işlem yalnızca otel sahibine açıktır.");
    }

    private async Task EnsureOwnerForAddAsync(string actorId, CancellationToken ct)
    {
        if (!tenant.IsResolved || tenant.Role != TenantRole.Owner || tenant.UserId != actorId
            || string.IsNullOrEmpty(actorId))
            throw new UnauthorizedAccessException("Bu işlem yalnızca otel sahibine açıktır.");

        TenantMembership? owner;
        if (db.Database.IsRelational())
        {
            // The raw SELECT is deliberately terminal: FOR UPDATE locks the current membership
            // row in PostgreSQL and must not be wrapped by a composed EF query.
            var locked = await db.TenantMemberships.FromSqlInterpolated($@"
                SELECT * FROM ""TenantMemberships""
                WHERE ""TenantId"" = {tenant.Tenant.Id} AND ""UserId"" = {actorId}
                FOR UPDATE").AsNoTracking().ToListAsync(ct);
            owner = locked.SingleOrDefault();
        }
        else
        {
            owner = await db.TenantMemberships.AsNoTracking()
                .SingleOrDefaultAsync(m => m.TenantId == tenant.Tenant.Id && m.UserId == actorId, ct);
        }

        if (owner is not { Role: TenantRole.Owner, IsActive: true }
            || !await db.Tenants.AsNoTracking().AnyAsync(t => t.Id == tenant.Tenant.Id && t.IsActive, ct))
            throw new UnauthorizedAccessException("Bu işlem yalnızca otel sahibine açıktır.");
    }

    // Recheck both the actor's Owner membership and the target role in the UPDATE predicate.
    // A platform Owner transfer can race a form submission; stale tracked entities must not
    // overwrite/deactivate a membership that was promoted to Owner in the meantime.
    private IQueryable<TenantMembership> MutablePersonnel(string actorId, string userId) =>
        db.TenantMemberships.Where(m => m.TenantId == tenant.Tenant.Id && m.UserId == userId
            && (m.Role == TenantRole.Administrator || m.Role == TenantRole.Staff)
            && db.TenantMemberships.Any(owner => owner.TenantId == tenant.Tenant.Id
                && owner.UserId == actorId && owner.Role == TenantRole.Owner && owner.IsActive));

    private static void EnsurePersonnelRole(TenantRole role)
    {
        if (role is not (TenantRole.Administrator or TenantRole.Staff))
            throw new ArgumentException("Yalnızca Administrator veya Staff rolü seçilebilir.");
    }
}
