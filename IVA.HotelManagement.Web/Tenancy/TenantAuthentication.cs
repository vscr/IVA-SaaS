using System.Security.Claims;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace IVA.HotelManagement.Web.Tenancy;

public sealed class TenantHostingOptions
{
    public bool EnableMultiTenantHosting { get; set; }
}

// Host is resolved before authentication; the immutable data scope is bound after authentication.
public sealed class TenantRequest
{
    public TenantIdentity? Tenant { get; private set; }

    // True when the request targets the super-admin platform host: no tenant is resolved and standard
    // (non-tenant-bound) Identity auth applies. Set once by TenantHostMiddleware.
    public bool IsPlatform { get; private set; }

    public void Resolve(TenantIdentity tenant)
    {
        if (Tenant != null) throw new InvalidOperationException("İstek oteli yeniden atanamaz.");
        Tenant = tenant;
    }

    public void MarkPlatform() => IsPlatform = true;
}

public sealed class TenantAuthentication(ApplicationDbContext db, TenantRequest request, IOptions<IdentityOptions>? identityOptions = null)
{
    public const string TenantClaim = "iva:tenant_id";
    public const string RoleClaim = "iva:tenant_role";

    public Task<TenantRole?> GetRoleAsync(string userId, CancellationToken ct = default)
    {
        var id = request.Tenant?.Id ?? Guid.Empty;
        return db.TenantMemberships.AsNoTracking()
            .Where(m => m.TenantId == id && m.UserId == userId && m.IsActive && m.Tenant.IsActive)
            .Select(m => (TenantRole?)m.Role).SingleOrDefaultAsync(ct);
    }

    public bool IsBoundToHost(ClaimsPrincipal? principal)
    {
        var claims = principal?.FindAll(TenantClaim).ToArray();
        return request.Tenant != null && claims?.Length == 1
            && Guid.TryParse(claims[0].Value, out var id) && id == request.Tenant.Id;
    }

    public async Task ValidateAsync(CookieValidatePrincipalContext cookie)
    {
        var userId = cookie.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        var id = request.Tenant?.Id ?? Guid.Empty;
        var membership = userId == null ? null : await db.TenantMemberships.AsNoTracking()
            .Where(m => m.TenantId == id && m.UserId == userId && m.IsActive && m.Tenant.IsActive)
            .Select(m => new { m.Role, m.User.SecurityStamp }).SingleOrDefaultAsync(cookie.HttpContext.RequestAborted);
        var stampClaim = identityOptions?.Value.ClaimsIdentity.SecurityStampClaimType ?? "AspNet.Identity.SecurityStamp";
        // Check the original ticket BEFORE Identity's periodic refresh can replace its claims.
        // Password reset/change and role changes must revoke old sessions on the next request.
        if (!IsBoundToHost(cookie.Principal) || membership == null || !Enum.IsDefined(membership.Role)
            || cookie.Principal!.FindFirstValue(RoleClaim) != ((int)membership.Role).ToString(System.Globalization.CultureInfo.InvariantCulture)
            || string.IsNullOrEmpty(membership.SecurityStamp)
            || cookie.Principal!.FindFirstValue(stampClaim) != membership.SecurityStamp)
        {
            cookie.RejectPrincipal();
            return;
        }
        cookie.ReplacePrincipal(Project(cookie.Principal!, request.Tenant!.Id, membership.Role));
    }

    public static ClaimsPrincipal Project(ClaimsPrincipal principal, Guid tenantId, TenantRole role)
    {
        var identities = principal.Identities.Select(identity =>
        {
            var clean = new ClaimsIdentity(identity.Claims.Where(c => c.Type != identity.RoleClaimType
                && c.Type != ClaimTypes.Role && c.Type != TenantClaim && c.Type != RoleClaim), identity.AuthenticationType,
                identity.NameClaimType, identity.RoleClaimType);
            return clean;
        }).ToArray();
        var primary = identities.First(i => i.IsAuthenticated);
        primary.AddClaim(new Claim(TenantClaim, tenantId.ToString("D")));
        primary.AddClaim(new Claim(RoleClaim, ((int)role).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        primary.AddClaim(new Claim(primary.RoleClaimType, role switch
        {
            TenantRole.Owner or TenantRole.Administrator => "Admin",
            TenantRole.Staff => "Staff",
            TenantRole.Agency => "Agency",
            _ => throw new UnauthorizedAccessException("Geçersiz otel rolü.")
        }));
        return new ClaimsPrincipal(identities);
    }
}

public sealed class TenantClaimsPrincipalFactory(
    UserManager<ApplicationUser> users, RoleManager<IdentityRole> roles, IOptions<IdentityOptions> identityOptions,
    IOptions<TenantHostingOptions> hosting, TenantAuthentication authentication, TenantRequest request)
    : UserClaimsPrincipalFactory<ApplicationUser, IdentityRole>(users, roles, identityOptions)
{
    public override async Task<ClaimsPrincipal> CreateAsync(ApplicationUser user)
    {
        var principal = await base.CreateAsync(user);
        // A stored user claim must never manufacture proof that this sign-in completed MFA.
        foreach (var identity in principal.Identities)
            foreach (var claim in identity.FindAll(IVA.HotelManagement.Web.Platform.PlatformMfa.MfaClaim).ToArray())
                identity.RemoveClaim(claim);
        // Single-tenant mode or the platform host → standard Identity principal (no tenant projection).
        if (!hosting.Value.EnableMultiTenantHosting || request.IsPlatform) return principal;
        var role = await authentication.GetRoleAsync(user.Id);
        if (request.Tenant == null || role == null || !Enum.IsDefined(role.Value))
            throw new UnauthorizedAccessException("Bu otele erişim yetkiniz yok.");
        return TenantAuthentication.Project(principal, request.Tenant.Id, role.Value);
    }
}
