using System.Security.Cryptography;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Web.Platform;
using IVA.HotelManagement.Web.Tenancy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Web.Services;

// Identity's reset token supplies one-use stamp/concurrency checks. The envelope additionally
// binds it to a resolved hotel host and a short expiry, without persisting a bearer token.
public sealed class TenantPasswordRecovery(ApplicationDbContext db, UserManager<ApplicationUser> users,
    IDataProtectionProvider protection, TenantRequest tenant, PlatformAuthorization platform, TimeProvider? time = null)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private sealed record Ticket(string UserId, DateTimeOffset Expires, string IdentityToken);

    public async Task<(ApplicationUser User, string Code)?> IssueAsync(string email, string host, CancellationToken ct)
    {
        if (tenant.Tenant == null || tenant.IsPlatform || string.IsNullOrWhiteSpace(host)) return null;
        var user = await users.FindByEmailAsync(email.Trim());
        if (user == null || !await EligibleAsync(user, ct)) return null;
        var token = await users.GeneratePasswordResetTokenAsync(user);
        return (user, Protector(host).Protect(JsonSerializer.Serialize(new Ticket(user.Id, clock.GetUtcNow().Add(Lifetime), token))));
    }

    public async Task<IdentityResult> ResetAsync(string? code, string host, string password, CancellationToken ct)
    {
        if (tenant.Tenant == null || tenant.IsPlatform || string.IsNullOrWhiteSpace(host)
            || string.IsNullOrEmpty(code) || code.Length > 16384) return Invalid();
        Ticket? ticket;
        try { ticket = JsonSerializer.Deserialize<Ticket>(Protector(host).Unprotect(code)); }
        catch (Exception e) when (e is CryptographicException or JsonException or FormatException or ArgumentException)
        { return Invalid(); }
        if (ticket == null || string.IsNullOrWhiteSpace(ticket.UserId) || string.IsNullOrEmpty(ticket.IdentityToken)
            || ticket.Expires <= clock.GetUtcNow() || ticket.Expires > clock.GetUtcNow().Add(Lifetime)) return Invalid();
        var user = await users.FindByIdAsync(ticket.UserId);
        if (user == null || !await EligibleAsync(user, ct)) return Invalid();
        return await users.ResetPasswordAsync(user, ticket.IdentityToken, password);
    }

    private async Task<bool> EligibleAsync(ApplicationUser user, CancellationToken ct) =>
        !platform.IsConfiguredOwner(user) && !await users.IsLockedOutAsync(user)
        && await db.TenantMemberships.AsNoTracking().AnyAsync(m => m.TenantId == tenant.Tenant!.Id
            && m.UserId == user.Id && m.IsActive && m.Tenant.IsActive
            && (m.Role == TenantRole.Owner || m.Role == TenantRole.Administrator || m.Role == TenantRole.Staff), ct);

    private IDataProtector Protector(string host) => protection.CreateProtector("IVA.TenantPasswordReset.v1",
        tenant.Tenant!.Id.ToString("N"), host.ToLowerInvariant());
    private static IdentityResult Invalid() => IdentityResult.Failed(new IdentityError { Code = "InvalidToken" });
}
