using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services.Tenancy;

// Platform-internal operations. Do not expose mutation methods to hotel admins.
// Global catalog access does not confer permission to query hotel business data.
public sealed class TenantCatalogService(ApplicationDbContext db, TenantProvisioningService? provisioning = null)
{
    // Only the platform-owner endpoint may call this global catalog operation.
    public async Task SetModulesAsync(Guid tenantId, string? packageName, IEnumerable<string> modules, CancellationToken ct = default)
    {
        var selected = modules.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (selected.Any(m => m == null || !IVA.HotelManagement.Core.Constants.ModuleKeys.SettingKeys.ContainsKey(m)))
            throw new ArgumentException("Geçersiz modül seçimi.");
        packageName = packageName?.Trim();
        if (packageName?.Length > 100) throw new ArgumentException("Paket adı en fazla 100 karakter olabilir.");
        // The generic form preserves the current Channex grant. Read it only while holding the same
        // tenant lock as Enable/Disable, otherwise a stale read could restore a just-revoked grant.
        await using var gate = db.Database.IsRelational() ? new ChannexDatabaseLock(db, tenantId) : null;
        if (gate != null) await gate.AcquireAsync(ct);
        var tenant = await db.Tenants.SingleOrDefaultAsync(t => t.Id == tenantId, ct)
            ?? throw new InvalidOperationException("Otel bulunamadı.");
        tenant.PackageName = string.IsNullOrEmpty(packageName) ? null : packageName;
        // Channex is owned exclusively by the dedicated single-activation control (grant + verified setup +
        // remote webhook). This generic module form must never toggle it, so its current grant is preserved
        // regardless of what the form submits — no direct registration path can bypass the activation flow.
        var effective = selected.Select(m => m.ToLowerInvariant())
            .Where(m => m != IVA.HotelManagement.Core.Constants.ModuleKeys.ChannelChannex)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (IVA.HotelManagement.Core.Constants.ModuleKeys.ReadAllowed(tenant.AllowedModulesJson)
            .Contains(IVA.HotelManagement.Core.Constants.ModuleKeys.ChannelChannex))
            effective.Add(IVA.HotelManagement.Core.Constants.ModuleKeys.ChannelChannex);
        tenant.AllowedModulesJson = System.Text.Json.JsonSerializer.Serialize(effective.Order());
        await db.SaveChangesAsync(ct);
    }

    // Platform paket formu. Channex yetkisi burada verilmez/kaldırılmaz; çağıran tek etkinleştirme akışını kullanır.
    public async Task SetPackageAsync(Guid tenantId, string? packageName, IEnumerable<string>? modules, CancellationToken ct = default)
    {
        var package = TenantPackages.Normalize(packageName);
        var selected = TenantPackages.NormalizeSelection(package, modules);
        await using var gate = db.Database.IsRelational() ? new ChannexDatabaseLock(db, tenantId) : null;
        if (gate != null) await gate.AcquireAsync(ct);
        var tenant = await db.Tenants.SingleOrDefaultAsync(t => t.Id == tenantId, ct)
            ?? throw new InvalidOperationException("Otel bulunamadı.");
        ApplyPackage(tenant, package, selected);
        await db.SaveChangesAsync(ct);
    }

    // Normalize edilmiş seçimi izlenen tenant'a yazar; Channex yetkisini değiştirmez. Çağıran Channex kilidini tutmalıdır.
    public static void ApplyPackage(Tenant tenant, string package, IEnumerable<string> selected)
    {
        var channexGranted = ModuleKeys.ReadAllowed(tenant.AllowedModulesJson).Contains(ModuleKeys.ChannelChannex);
        if (package == TenantPackages.Standard && channexGranted)
            throw new InvalidOperationException("Standart pakete geçmeden önce Channex kapatılmalıdır.");
        var effective = selected.Where(m => m != ModuleKeys.ChannelChannex).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (channexGranted) effective.Add(ModuleKeys.ChannelChannex);
        tenant.PackageName = package;
        tenant.AllowedModulesJson = System.Text.Json.JsonSerializer.Serialize(effective.Order());
    }

    public async Task<Tenant> CreateAsync(string slug, string name, CancellationToken ct = default,
        TenantKind kind = TenantKind.Live)
    {
        slug = TenantNames.NormalizeSlug(slug);
        name = name.Trim();
        if (name.Length is < 1 or > 200) throw new ArgumentException("Otel adı 1–200 karakter olmalıdır.", nameof(name));
        if (!Enum.IsDefined(kind)) throw new ArgumentException("Otel türü Demo ya da Canlı olmalıdır.", nameof(kind));
        if (await db.Tenants.AnyAsync(t => t.Slug == slug, ct)) throw new InvalidOperationException("Bu otel kısa adı zaten kayıtlı.");
        var tenant = new Tenant { Slug = slug, Name = name, Kind = kind }; // Draft until explicitly activated.
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync(ct);
        return tenant;
    }

    // Demo -> Live only needs the confirmation box. Live -> Demo makes the hotel deletable, so it also needs
    // the hotel's short name typed exactly. Every check is repeated here; the screen is not trusted.
    public async Task ChangeKindAsync(Guid tenantId, TenantKind kind, bool confirmed, string? typedSlug,
        CancellationToken ct = default)
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentException("Otel türü Demo ya da Canlı olmalıdır.", nameof(kind));
        var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Id == tenantId, ct)
            ?? throw new InvalidOperationException("Otel bulunamadı.");
        if (tenant.Kind == kind) return;
        if (!confirmed) throw new InvalidOperationException("Tür değişikliği için onay kutusunu işaretleyin.");
        if (kind == TenantKind.Demo && !string.Equals((typedSlug ?? "").Trim(), tenant.Slug, StringComparison.Ordinal))
            throw new InvalidOperationException("Oteli Demo yapmak için otelin kısa adını birebir yazın.");
        tenant.Kind = kind;
        await db.SaveChangesAsync(ct);
    }

    // Sets the tenant's single address. Business rule: one domain per tenant. If the tenant has no
    // domain yet it is added (unverified); if it already has one, use ChangeAddressAsync instead.
    public async Task<TenantDomain> AddDomainAsync(Guid tenantId, string host, CancellationToken ct = default)
    {
        host = TenantNames.NormalizeHost(host);
        if (!await db.Tenants.AnyAsync(t => t.Id == tenantId, ct)) throw new InvalidOperationException("Otel bulunamadı.");
        if (await db.TenantDomains.AnyAsync(d => d.TenantId == tenantId, ct))
            throw new InvalidOperationException("Otelin zaten bir adresi var. 'Adresi değiştir' işlemini kullanın.");
        if (await db.TenantDomains.AnyAsync(d => d.Host == host, ct))
            throw new InvalidOperationException("Bu adres başka bir otel tarafından kullanılıyor.");
        var domain = new TenantDomain { TenantId = tenantId, Host = host, IsPrimary = true };
        db.TenantDomains.Add(domain);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { db.ChangeTracker.Clear(); throw new InvalidOperationException("Bu adres başka bir otel tarafından kullanılıyor ya da otelin zaten bir adresi var."); }
        return domain;
    }

    // Sets or atomically changes the tenant's single address. The old host stops resolving immediately;
    // the new host starts unverified so traffic is not served until re-verification.
    public async Task<TenantDomain> ChangeAddressAsync(Guid tenantId, string host, CancellationToken ct = default)
    {
        host = TenantNames.NormalizeHost(host);
        if (!await db.Tenants.AnyAsync(t => t.Id == tenantId, ct)) throw new InvalidOperationException("Otel bulunamadı.");
        var clash = await db.TenantDomains.AsNoTracking().FirstOrDefaultAsync(d => d.Host == host, ct);
        if (clash != null && clash.TenantId != tenantId)
            throw new InvalidOperationException("Bu adres başka bir otel tarafından kullanılıyor.");

        var useTx = db.Database.IsRelational();
        var tx = useTx ? await db.Database.BeginTransactionAsync(ct) : null;
        try
        {
            var current = await db.TenantDomains.Where(d => d.TenantId == tenantId).ToListAsync(ct);
            var same = current.SingleOrDefault(d => d.Host == host);
            if (same != null && current.Count == 1)
            {
                if (tx != null) await tx.CommitAsync(ct);
                return same; // Re-submitted the same address: keep its verification state.
            }
            db.TenantDomains.RemoveRange(current);
            await db.SaveChangesAsync(ct);
            var domain = new TenantDomain { TenantId = tenantId, Host = host, IsPrimary = true, VerifiedAt = null };
            db.TenantDomains.Add(domain);
            await db.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);
            return domain;
        }
        catch (DbUpdateException)
        {
            if (tx != null) await tx.RollbackAsync(CancellationToken.None);
            db.ChangeTracker.Clear();
            throw new InvalidOperationException("Adres değiştirilemedi (adres kullanımda veya eşzamanlı değişiklik). Tekrar deneyin.");
        }
        catch { if (tx != null) await tx.RollbackAsync(CancellationToken.None); db.ChangeTracker.Clear(); throw; }
        finally { if (tx != null) await tx.DisposeAsync(); }
    }

    // Marks a domain as the hotel's primary (canonical) host and demotes the others.
    public async Task SetPrimaryDomainAsync(Guid domainId, CancellationToken ct = default)
    {
        var domain = await db.TenantDomains.FirstOrDefaultAsync(d => d.Id == domainId, ct)
            ?? throw new InvalidOperationException("Domain bulunamadı.");
        var siblings = await db.TenantDomains.Where(d => d.TenantId == domain.TenantId).ToListAsync(ct);
        foreach (var d in siblings) d.IsPrimary = d.Id == domainId;
        await db.SaveChangesAsync(ct);
    }

    public async Task<TenantIdentity?> ResolveHostAsync(string host, CancellationToken ct = default)
    {
        try { host = TenantNames.NormalizeHost(host); }
        catch (ArgumentException) { return null; }
        return await db.TenantDomains.AsNoTracking()
            .Where(d => d.Host == host && d.VerifiedAt != null && d.Tenant.IsActive)
            .Select(d => new TenantIdentity(d.TenantId, d.Tenant.Slug, d.Tenant.Name, d.Tenant.TimeZoneId)).SingleOrDefaultAsync(ct);
    }

    public async Task<bool> IsVerifiedInactiveHostAsync(string host, CancellationToken ct = default)
    {
        try { host = TenantNames.NormalizeHost(host); }
        catch (ArgumentException) { return false; }
        return await db.TenantDomains.AnyAsync(d => d.Host == host && d.VerifiedAt != null && !d.Tenant.IsActive, ct);
    }

    // --- Platform onboarding operations (platform owners only; global catalog, not tenant-scoped) ---

    public async Task<List<Tenant>> ListAsync(CancellationToken ct = default) =>
        await db.Tenants.AsNoTracking()
            .Include(t => t.Domains)
            .Include(t => t.Memberships).ThenInclude(m => m.User)
            .OrderBy(t => t.Slug)
            .ToListAsync(ct);

    public async Task SetActiveAsync(Guid tenantId, bool active, CancellationToken ct = default)
    {
        // Suspending a hotel must wait for or refuse an in-flight Channex writer. Once committed,
        // any worker/manual/webhook run obtains this lock and rechecks IsActive before HTTP or writes.
        await using var gate = db.Database.IsRelational() ? new ChannexDatabaseLock(db, tenantId) : null;
        if (gate != null) await gate.AcquireAsync(ct);
        var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Id == tenantId, ct)
            ?? throw new InvalidOperationException("Otel bulunamadı.");
        if (active)
        {
            if (!await db.TenantDomains.AnyAsync(d => d.TenantId == tenantId && d.VerifiedAt != null, ct))
                throw new InvalidOperationException("Oteli etkinleştirmek için doğrulanmış bir adres gerekir.");
            if (!await db.TenantMemberships.AnyAsync(m => m.TenantId == tenantId && m.Role == TenantRole.Owner && m.IsActive, ct))
                throw new InvalidOperationException("Oteli etkinleştirmek için aktif bir otel sahibi gerekir.");
        }
        // Do not expose a draft hotel while its defaults are only partly provisioned. A failed seed
        // must leave a new hotel inactive; a retry fills only missing defaults.
        if (active && provisioning is not null) await provisioning.SeedDefaultsAsync(tenantId, ct);
        tenant.IsActive = active;
        await db.SaveChangesAsync(ct);
    }

    // Genel section save: name + time zone only (never touches domain, owner or module fields).
    public async Task UpdateGeneralAsync(Guid tenantId, string name, string timeZoneId, CancellationToken ct = default)
    {
        name = (name ?? string.Empty).Trim();
        if (name.Length is < 1 or > 200) throw new ArgumentException("Otel adı 1–200 karakter olmalıdır.", nameof(name));
        timeZoneId = (timeZoneId ?? string.Empty).Trim();
        try { _ = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        { throw new ArgumentException("Geçerli bir saat dilimi seçin.", nameof(timeZoneId)); }
        var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Id == tenantId, ct)
            ?? throw new InvalidOperationException("Otel bulunamadı.");
        tenant.Name = name;
        tenant.TimeZoneId = timeZoneId;
        await db.SaveChangesAsync(ct);
    }

    public async Task SetTimeZoneAsync(Guid tenantId, string timeZoneId, CancellationToken ct = default)
    {
        timeZoneId = (timeZoneId ?? string.Empty).Trim();
        try { _ = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        { throw new ArgumentException("Geçerli bir saat dilimi kimliği girin.", nameof(timeZoneId)); }

        var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Id == tenantId, ct)
            ?? throw new InvalidOperationException("Otel bulunamadı.");
        tenant.TimeZoneId = timeZoneId;
        await db.SaveChangesAsync(ct);
    }

    // Ownership must be verified out-of-band by the operator before this is called.
    public async Task VerifyDomainAsync(Guid tenantId, Guid domainId, CancellationToken ct = default)
    {
        // The domain must belong to the tenant named in the route — a domainId for another tenant is refused.
        var domain = await db.TenantDomains.FirstOrDefaultAsync(d => d.Id == domainId && d.TenantId == tenantId, ct)
            ?? throw new InvalidOperationException("Adres bulunamadı veya bu otele ait değil.");
        domain.VerifiedAt ??= DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task RemoveDomainAsync(Guid domainId, CancellationToken ct = default)
    {
        var domain = await db.TenantDomains.FirstOrDefaultAsync(d => d.Id == domainId, ct);
        if (domain is null) return;
        if (await db.Tenants.AnyAsync(t => t.Id == domain.TenantId && t.IsActive, ct))
            throw new InvalidOperationException("Aktif otelin adresi kaldırılamaz. Önce oteli askıya alın veya 'Adresi değiştir' kullanın.");
        var wasPrimary = domain.IsPrimary;
        db.TenantDomains.Remove(domain);
        await db.SaveChangesAsync(ct);

        // If the primary was removed, promote another domain so the hotel keeps a canonical host.
        if (wasPrimary)
        {
            var next = await db.TenantDomains
                .Where(d => d.TenantId == domain.TenantId)
                .OrderByDescending(d => d.VerifiedAt != null).ThenBy(d => d.Host)
                .FirstOrDefaultAsync(ct);
            if (next is not null) { next.IsPrimary = true; await db.SaveChangesAsync(ct); }
        }
    }

    public async Task AddMembershipAsync(Guid tenantId, string userEmailOrName, TenantRole role, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(role)) throw new ArgumentException("Geçersiz rol.", nameof(role));
        if (!await db.Tenants.AnyAsync(t => t.Id == tenantId, ct)) throw new InvalidOperationException("Otel bulunamadı.");

        // Match on Identity's normalized (upper-cased) columns so case doesn't matter — a plain
        // Email == key comparison is case-sensitive on PostgreSQL and would miss e.g. "Admin@x.com".
        var key = (userEmailOrName ?? string.Empty).Trim().ToUpperInvariant();
        var user = await db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == key || u.NormalizedUserName == key, ct)
            ?? throw new InvalidOperationException("Kullanıcı bulunamadı.");

        // One Owner per tenant: adding/promoting a second Owner (a different user) is refused here and,
        // for concurrent writers, by the partial unique index. Owner replacement goes through ChangeOwnerAsync.
        if (role == TenantRole.Owner
            && await db.TenantMemberships.AnyAsync(m => m.TenantId == tenantId && m.Role == TenantRole.Owner && m.UserId != user.Id, ct))
            throw new InvalidOperationException("Otelin zaten bir sahibi var. İkinci sahip eklenemez; 'Otel sahibini değiştir' işlemini kullanın.");

        var membership = await db.TenantMemberships.FirstOrDefaultAsync(m => m.TenantId == tenantId && m.UserId == user.Id, ct);
        // Never orphan an active hotel by demoting its (sole) Owner via a role change.
        if (membership is { Role: TenantRole.Owner } && role != TenantRole.Owner
            && await db.Tenants.AnyAsync(t => t.Id == tenantId && t.IsActive, ct))
            throw new InvalidOperationException("Aktif bir otel sahipsiz bırakılamaz. Önce yeni sahip atayın veya oteli askıya alın.");
        if (membership is null)
            db.TenantMemberships.Add(new TenantMembership { TenantId = tenantId, UserId = user.Id, Role = role, IsActive = true });
        else
        {
            membership.Role = role;
            membership.IsActive = true;
        }
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { db.ChangeTracker.Clear(); throw new InvalidOperationException("Otelin zaten bir sahibi var. İkinci sahip eklenemez."); }
    }

    // Atomically transfers Owner. The previous Owner's membership in THIS tenant is removed (their access
    // here ends); the new user becomes the active Owner. The Identity account is not deleted, its global
    // password is not reset, and memberships in other tenants are untouched.
    public async Task ChangeOwnerAsync(Guid tenantId, string userEmailOrName, CancellationToken ct = default)
    {
        if (!await db.Tenants.AnyAsync(t => t.Id == tenantId, ct)) throw new InvalidOperationException("Otel bulunamadı.");
        var key = (userEmailOrName ?? string.Empty).Trim().ToUpperInvariant();
        if (key.Length == 0) throw new ArgumentException("Yeni otel sahibinin e-postası zorunludur.");
        var user = await db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == key || u.NormalizedUserName == key, ct)
            ?? throw new InvalidOperationException("Kullanıcı bulunamadı. Yeni sahip için hesabın önceden var olması gerekir.");

        var useTx = db.Database.IsRelational();
        var tx = useTx ? await db.Database.BeginTransactionAsync(ct) : null;
        try
        {
            var memberships = await db.TenantMemberships.Where(m => m.TenantId == tenantId).ToListAsync(ct);
            var currentOwner = memberships.SingleOrDefault(m => m.Role == TenantRole.Owner);
            if (currentOwner is { } o && o.UserId == user.Id)
            {
                o.IsActive = true; // Already the owner — just ensure access.
                await db.SaveChangesAsync(ct);
                if (tx != null) await tx.CommitAsync(ct);
                return;
            }
            if (currentOwner is not null) db.TenantMemberships.Remove(currentOwner);
            await db.SaveChangesAsync(ct); // Free the single-owner slot before assigning the new one.

            var target = memberships.SingleOrDefault(m => m.UserId == user.Id && m != currentOwner);
            if (target is not null) { target.Role = TenantRole.Owner; target.IsActive = true; }
            else db.TenantMemberships.Add(new TenantMembership { TenantId = tenantId, UserId = user.Id, Role = TenantRole.Owner, IsActive = true });
            await db.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);
        }
        catch (DbUpdateException)
        {
            if (tx != null) await tx.RollbackAsync(CancellationToken.None);
            db.ChangeTracker.Clear();
            throw new InvalidOperationException("Otel sahibi değişikliği tamamlanamadı (eşzamanlı değişiklik). Tekrar deneyin.");
        }
        catch { if (tx != null) await tx.RollbackAsync(CancellationToken.None); db.ChangeTracker.Clear(); throw; }
        finally { if (tx != null) await tx.DisposeAsync(); }
    }

    public async Task SetMembershipActiveAsync(Guid tenantId, string userId, bool active, CancellationToken ct = default)
    {
        var membership = await db.TenantMemberships.FirstOrDefaultAsync(m => m.TenantId == tenantId && m.UserId == userId, ct)
            ?? throw new InvalidOperationException("Üyelik bulunamadı.");
        // An active tenant may never be left without an active Owner.
        if (!active && membership.Role == TenantRole.Owner
            && await db.Tenants.AnyAsync(t => t.Id == tenantId && t.IsActive, ct))
            throw new InvalidOperationException("Aktif bir otel sahipsiz bırakılamaz. Önce yeni sahip atayın veya oteli askıya alın.");
        membership.IsActive = active;
        await db.SaveChangesAsync(ct);
    }

    // Single tenant with domains + memberships (for the platform detail page).
    public async Task<Tenant?> GetAsync(Guid tenantId, CancellationToken ct = default) =>
        await db.Tenants.AsNoTracking()
            .Include(t => t.Domains)
            .Include(t => t.Memberships).ThenInclude(m => m.User)
            .FirstOrDefaultAsync(t => t.Id == tenantId, ct);

    // Pre-migration integrity check: reports tenants that violate the one-domain / one-Owner rules so an
    // operator can fix them by hand before the unique indexes are applied. Never mutates data.
    public async Task<IReadOnlyList<string>> FindIntegrityConflictsAsync(CancellationToken ct = default)
    {
        var report = new List<string>();
        foreach (var id in await db.TenantDomains.GroupBy(d => d.TenantId).Where(g => g.Count() > 1).Select(g => g.Key).ToListAsync(ct))
            report.Add($"Otel {id}: birden çok domain kayıtlı (tek adrese indirin).");
        foreach (var id in await db.TenantMemberships.Where(m => m.Role == TenantRole.Owner)
                     .GroupBy(m => m.TenantId).Where(g => g.Count() > 1).Select(g => g.Key).ToListAsync(ct))
            report.Add($"Otel {id}: birden çok Owner kayıtlı (tek sahibe indirin).");
        return report;
    }
}

public sealed class TenantAccessService(ApplicationDbContext db, TenantCatalogService catalog, TenantContext context)
{
    // Public sites may resolve a tenant without authenticating, but this grants no management role.
    public async Task InitializePublicAsync(string host, CancellationToken ct = default)
    {
        var tenant = await catalog.ResolveHostAsync(host, ct) ?? throw new UnauthorizedAccessException("Otel erişime açık değil.");
        context.Initialize(tenant);
    }

    public async Task InitializeUserAsync(string host, string userId, CancellationToken ct = default)
    {
        var tenant = await catalog.ResolveHostAsync(host, ct) ?? throw new UnauthorizedAccessException("Otel erişime açık değil.");
        var membership = await db.TenantMemberships.AsNoTracking()
            .SingleOrDefaultAsync(m => m.TenantId == tenant.Id && m.UserId == userId && m.IsActive, ct);
        if (membership == null || !Enum.IsDefined(membership.Role)) throw new UnauthorizedAccessException("Bu otele erişim yetkiniz yok.");
        context.Initialize(tenant, userId, membership.Role);
    }

    // Only trusted background dispatchers may call this; never bind tenantId from an HTTP request.
    public async Task InitializeJobAsync(Guid tenantId, CancellationToken ct = default)
    {
        var tenant = await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId && t.IsActive)
            .Select(t => new TenantIdentity(t.Id, t.Slug, t.Name, t.TimeZoneId)).SingleOrDefaultAsync(ct)
            ?? throw new UnauthorizedAccessException("Otel erişime açık değil.");
        context.Initialize(tenant);
    }

    // Trusted platform workflows must inspect draft/inactive tenants before activation. Never bind
    // tenantId from a public request; callers must already be protected by PlatformOwner.
    public async Task InitializePlatformAsync(Guid tenantId, CancellationToken ct = default)
    {
        var tenant = await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId)
            .Select(t => new TenantIdentity(t.Id, t.Slug, t.Name, t.TimeZoneId)).SingleOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("Otel bulunamadı.");
        context.Initialize(tenant);
    }
}
