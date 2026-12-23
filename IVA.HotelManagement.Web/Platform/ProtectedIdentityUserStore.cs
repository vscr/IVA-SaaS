using System.Security.Cryptography;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;

namespace IVA.HotelManagement.Web.Platform;

// Identity's authenticator seed and recovery codes otherwise use plaintext token values.
// The purpose binds ciphertext to its account and token kind; losing the keyring fails closed.
public sealed class ProtectedIdentityUserStore(ApplicationDbContext context, IDataProtectionProvider protection,
    IdentityErrorDescriber describer) : UserStore<ApplicationUser, IdentityRole, ApplicationDbContext>(context, describer)
{
    private const string Prefix = "iva-protected-v1:";
    private static bool Private(string provider, string name) => provider == PlatformMfa.TokenProvider
        || (provider == "[AspNetUserStore]" && name is "AuthenticatorKey" or "RecoveryCodes");

    public override Task SetTokenAsync(ApplicationUser user, string loginProvider, string name, string? value,
        CancellationToken cancellationToken = default) => base.SetTokenAsync(user, loginProvider, name,
            Private(loginProvider, name) && value != null ? Prefix + Protector(user.Id, loginProvider, name).Protect(value) : value,
            cancellationToken);

    public override async Task<string?> GetTokenAsync(ApplicationUser user, string loginProvider, string name,
        CancellationToken cancellationToken = default)
    {
        var value = await base.GetTokenAsync(user, loginProvider, name, cancellationToken);
        if (!Private(loginProvider, name) || value == null) return value;
        if (!value.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        try { return Protector(user.Id, loginProvider, name).Unprotect(value[Prefix.Length..]); }
        catch (CryptographicException) { return null; }
    }

    private IDataProtector Protector(string user, string provider, string name) =>
        protection.CreateProtector("IVA.Identity.PrivateToken.v1", user, provider, name);
}
