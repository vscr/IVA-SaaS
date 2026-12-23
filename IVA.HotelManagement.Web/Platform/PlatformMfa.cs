using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using IVA.HotelManagement.Web.Tenancy;
using Microsoft.Extensions.Options;

namespace IVA.HotelManagement.Web.Platform;

// Only the password-verified pending cookie can reach enrollment/challenge. It is never an
// application principal. PostgreSQL's account row lock serializes challenge consumption and replay checks.
public sealed class PlatformMfa(ApplicationDbContext db, UserManager<ApplicationUser> users,
    SignInManager<ApplicationUser> signIn, PlatformAuthorization authorization, TenantRequest tenantRequest,
    TenantAuthentication tenantAuthentication, IOptions<TenantHostingOptions> hosting)
{
    public const string Scheme = "IVA.Platform.Mfa.Pending";
    public const string TokenProvider = "IVA.Platform.Mfa.v1";
    public const string MfaClaim = "amr";
    public const string MfaValue = "mfa";
    private const string Nonce = "nonce";
    private const string Stamp = "stamp";
    private const string Host = "host";
    private const string Remember = "remember";
    private const string Return = "return";

    public async Task<bool> BeginAsync(HttpContext http, ApplicationUser user, string password, bool remember, string returnUrl)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(http.RequestAborted);
        await LockAsync(user.Id, http.RequestAborted);
        await db.Entry(user).ReloadAsync(http.RequestAborted);
        DetachTokens();
        if (!authorization.IsConfiguredOwner(user) || !await AllowedHereAsync(user) || !await signIn.CanSignInAsync(user) || await users.IsLockedOutAsync(user)) return false;
        if (!await users.CheckPasswordAsync(user, password))
        {
            Ensure(await users.AccessFailedAsync(user));
            await transaction.CommitAsync(http.RequestAborted);
            return false;
        }
        // Do not reset failures after the password: repeated correct passwords must not unlock code guessing.
        // Restarting an unconfirmed setup revokes its exposed seed as well as its pending ticket.
        if (!user.TwoFactorEnabled)
            Ensure(await users.ResetAuthenticatorKeyAsync(user));
        var pending = await NewPendingAsync(http, user, remember, returnUrl);
        await transaction.CommitAsync(http.RequestAborted);
        await WritePendingAsync(http, pending);
        return true;
    }

    public async Task<Pending?> ReadAsync(HttpContext http)
    {
        var ticket = await http.AuthenticateAsync(Scheme);
        var principal = ticket.Principal;
        var id = principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!ticket.Succeeded || ticket.Properties?.ExpiresUtc is not { } expires || expires <= DateTimeOffset.UtcNow
            || id == null || principal == null || principal.FindFirstValue(Host) != http.Request.Host.ToString().ToLowerInvariant()) return null;
        var user = await users.FindByIdAsync(id);
        if (user == null || !authorization.IsConfiguredOwner(user) || !await AllowedHereAsync(user) || !await signIn.CanSignInAsync(user)
            || await users.IsLockedOutAsync(user) || principal.FindFirstValue(Stamp) != user.SecurityStamp
            || principal.FindFirstValue(Nonce) != await users.GetAuthenticationTokenAsync(user, TokenProvider, Nonce)) return null;
        return new(user, principal.FindFirstValue(Nonce)!, principal.FindFirstValue(Remember) == "1",
            principal.FindFirstValue(Return) ?? "/Platform");
    }

    public async Task<Completion?> CompleteAsync(HttpContext http, string? code, bool recovery)
    {
        var pending = await ReadAsync(http);
        if (pending == null) return null;
        await using var transaction = await db.Database.BeginTransactionAsync(http.RequestAborted);
        await LockAsync(pending.User.Id, http.RequestAborted);
        await db.Entry(pending.User).ReloadAsync(http.RequestAborted);
        // Remove any tracked token read before the lock, then revalidate under it.
        DetachTokens();
        pending = await ReadAsync(http);
        if (pending == null) return null;
        var user = pending.User;
        var enrolling = !user.TwoFactorEnabled;
        var normalized = (code ?? "").Replace(" ", "");
        if (!recovery) normalized = normalized.Replace("-", "");
        var used = new List<UsedCode>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        bool valid;
        if (recovery)
            valid = !enrolling && normalized.Length is > 0 and <= 64
                && (await users.RedeemTwoFactorRecoveryCodeAsync(user, normalized)).Succeeded;
        else
        {
            var previous = await users.GetAuthenticationTokenAsync(user, TokenProvider, "used");
            if (previous != null) used = JsonSerializer.Deserialize<List<UsedCode>>(previous) ?? [];
            used.RemoveAll(x => x.At < now - 180);
            valid = normalized.Length == 6 && normalized.All(c => c is >= '0' and <= '9')
                && !used.Any(x => x.Digest == digest)
                && await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, normalized);
        }
        if (!valid)
        {
            Ensure(await users.AccessFailedAsync(user));
            await transaction.CommitAsync(http.RequestAborted);
            return new(false, false, pending.ReturnUrl, null);
        }
        if (recovery)
        {
            // A recovery code authorizes replacing the lost device; it never grants a password-only session.
            Ensure(await users.SetTwoFactorEnabledAsync(user, false));
            Ensure(await users.ResetAuthenticatorKeyAsync(user));
            var replacement = await NewPendingAsync(http, user, pending.RememberMe, pending.ReturnUrl);
            await transaction.CommitAsync(http.RequestAborted);
            await WritePendingAsync(http, replacement);
            return new(false, true, pending.ReturnUrl, null);
        }
        used.Add(new(digest, now));
        Ensure(await users.SetAuthenticationTokenAsync(user, TokenProvider, "used", JsonSerializer.Serialize(used)));
        Ensure(await users.RemoveAuthenticationTokenAsync(user, TokenProvider, Nonce));
        string[]? recoveryCodes = null;
        if (enrolling)
        {
            Ensure(await users.SetTwoFactorEnabledAsync(user, true));
            Ensure(await users.UpdateSecurityStampAsync(user));
            recoveryCodes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10))?.ToArray()
                ?? throw new InvalidOperationException("MFA persistence failed.");
        }
        Ensure(await users.ResetAccessFailedCountAsync(user));
        await transaction.CommitAsync(http.RequestAborted);
        // Claims factory still enforces the current tenant membership before a full cookie is issued.
        await signIn.SignInWithClaimsAsync(user, pending.RememberMe, [new Claim(MfaClaim, MfaValue)]);
        await http.SignOutAsync(Scheme);
        return new(true, false, pending.ReturnUrl, recoveryCodes);
    }

    public async Task<bool> ValidateSessionAsync(ClaimsPrincipal principal)
    {
        if (!authorization.IsConfiguredOwner(principal)) return true;
        if (!authorization.IsOwner(principal)) return false;
        var user = await signIn.ValidateSecurityStampAsync(principal);
        return user is not null && authorization.IsConfiguredOwner(user) && user.TwoFactorEnabled && await users.GetAuthenticatorKeyAsync(user) != null
            && !await users.IsLockedOutAsync(user);
    }

    public async Task<string[]?> RegenerateRecoveryCodesAsync(HttpContext http, string? password, string? code)
    {
        if (hosting.Value.EnableMultiTenantHosting && !tenantRequest.IsPlatform) return null;
        var user = await users.GetUserAsync(http.User);
        if (user == null) return null;
        await using var transaction = await db.Database.BeginTransactionAsync(http.RequestAborted);
        await LockAsync(user.Id, http.RequestAborted);
        await db.Entry(user).ReloadAsync(http.RequestAborted);
        DetachTokens();
        if (!await ValidateSessionAsync(http.User) || !await signIn.CanSignInAsync(user)) return null;
        var normalized = (code ?? "").Replace(" ", "").Replace("-", "");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        var previous = await users.GetAuthenticationTokenAsync(user, TokenProvider, "used");
        var used = previous == null ? [] : JsonSerializer.Deserialize<List<UsedCode>>(previous) ?? [];
        used.RemoveAll(x => x.At < now - 180);
        if (string.IsNullOrEmpty(password) || password.Length > 1024 || !await users.CheckPasswordAsync(user, password)
            || normalized.Length != 6 || !normalized.All(c => c is >= '0' and <= '9') || used.Any(x => x.Digest == digest)
            || !await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, normalized))
        {
            Ensure(await users.AccessFailedAsync(user));
            await transaction.CommitAsync(http.RequestAborted);
            return null;
        }
        used.Add(new(digest, now));
        Ensure(await users.SetAuthenticationTokenAsync(user, TokenProvider, "used", JsonSerializer.Serialize(used)));
        var codes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10))?.ToArray()
            ?? throw new InvalidOperationException("MFA persistence failed.");
        Ensure(await users.UpdateSecurityStampAsync(user));
        Ensure(await users.RemoveAuthenticationTokenAsync(user, TokenProvider, Nonce));
        Ensure(await users.ResetAccessFailedCountAsync(user));
        await transaction.CommitAsync(http.RequestAborted);
        var ticket = await http.AuthenticateAsync(IdentityConstants.ApplicationScheme);
        await signIn.SignInWithClaimsAsync(user, ticket.Properties ?? new AuthenticationProperties(), [new Claim(MfaClaim, MfaValue)]);
        return codes;
    }

    public async Task CancelAsync(HttpContext http)
    {
        var pending = await ReadAsync(http);
        if (pending == null) return;
        await using var transaction = await db.Database.BeginTransactionAsync(http.RequestAborted);
        await LockAsync(pending.User.Id, http.RequestAborted);
        await db.Entry(pending.User).ReloadAsync(http.RequestAborted);
        DetachTokens();
        pending = await ReadAsync(http);
        if (pending != null) Ensure(await users.RemoveAuthenticationTokenAsync(pending.User, TokenProvider, Nonce));
        await transaction.CommitAsync(http.RequestAborted);
    }

    private async Task<ClaimsPrincipal> NewPendingAsync(HttpContext http, ApplicationUser user, bool remember, string returnUrl)
    {
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        Ensure(await users.SetAuthenticationTokenAsync(user, TokenProvider, Nonce, nonce));
        return new(new ClaimsIdentity([
            new(ClaimTypes.NameIdentifier, user.Id), new(Stamp, user.SecurityStamp!), new(Nonce, nonce),
            new(Host, http.Request.Host.ToString().ToLowerInvariant()), new(Remember, remember ? "1" : "0"), new(Return, returnUrl)
        ], Scheme));
    }

    private static Task WritePendingAsync(HttpContext http, ClaimsPrincipal principal) => http.SignInAsync(Scheme, principal,
        new AuthenticationProperties { IsPersistent = false, AllowRefresh = false, ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(5) });
    private Task LockAsync(string id, CancellationToken ct) => db.Database.ExecuteSqlInterpolatedAsync(
        $"SELECT 1 FROM \"AspNetUsers\" WHERE \"Id\" = {id} FOR UPDATE", ct);
    private async Task<bool> AllowedHereAsync(ApplicationUser user) => !hosting.Value.EnableMultiTenantHosting || tenantRequest.IsPlatform
        || (await tenantAuthentication.GetRoleAsync(user.Id) is { } role && Enum.IsDefined(role));
    private void DetachTokens()
    {
        foreach (var entry in db.ChangeTracker.Entries<IdentityUserToken<string>>().ToArray()) entry.State = EntityState.Detached;
    }
    private static void Ensure(IdentityResult result)
    {
        if (!result.Succeeded) throw new InvalidOperationException("MFA persistence failed.");
    }
    public sealed record Pending(ApplicationUser User, string Nonce, bool RememberMe, string ReturnUrl);
    public sealed record Completion(bool Succeeded, bool Enroll, string ReturnUrl, string[]? RecoveryCodes);
    public sealed record UsedCode(string Digest, long At);
}
