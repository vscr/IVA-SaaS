using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services.Tenancy;

// All dependencies share the request DbContext, including the Identity EF store.
// A hotel is created together with its single Owner. A brand-new Identity account is created with the
// given password; an EXISTING account is only *associated* as Owner — its password, security stamp and
// profile are never changed (it keeps signing in with its own credentials).
// Linking an existing account is never silent: the caller must pass linkExistingConfirmed=true after the
// operator has seen which hotels the account already belongs to, and the password field must be empty
// (a typed password would never be used, so it is rejected instead of being ignored).
public sealed class TenantOnboardingService(ApplicationDbContext db, TenantCatalogService catalog,
    UserManager<ApplicationUser> users)
{
    public sealed record LinkedHotel(Guid TenantId, string Name, string Slug, TenantRole Role, bool IsActive);

    // OtherHotels: the hotels the owner account already belonged to before this hotel was created
    // (always empty for a brand-new account).
    public sealed record Result(Tenant Tenant, bool CreatedNewUser, IReadOnlyList<LinkedHotel> OtherHotels);

    public async Task<Result> CreateAsync(string slug, string name, string email, string password,
        string? fullName, bool linkExistingConfirmed = false, CancellationToken ct = default,
        TenantKind kind = TenantKind.Live)
    {
        email = email.Trim();
        if (string.IsNullOrWhiteSpace(email)) throw new ArgumentException("Yönetici e-posta adresi zorunludur.");

        // Checked before anything is written, so a refused link leaves no hotel behind.
        var existingUser = await users.FindByEmailAsync(email);
        IReadOnlyList<LinkedHotel> otherHotels = [];
        if (existingUser != null)
        {
            otherHotels = await LinkedHotelsAsync(existingUser.Id, ct);
            if (!string.IsNullOrEmpty(password))
                throw new ExistingOwnerAccountException(email, otherHotels, passwordProvided: true);
            if (!linkExistingConfirmed)
                throw new ExistingOwnerAccountException(email, otherHotels, passwordProvided: false);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        try
        {
            var tenant = await catalog.CreateAsync(slug, name, ct, kind);
            var user = await users.FindByEmailAsync(email);
            var createdNewUser = user is null;
            if (createdNewUser)
            {
                // The account vanished between the check and here: never fall back to creating one silently
                // when the operator only confirmed a link.
                if (existingUser != null) throw new InvalidOperationException("Bağlanacak hesap bulunamadı; formu yeniden gönderin.");
                // New account: the platform admin defines the initial password here.
                if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Yeni hesap için şifre zorunludur.");
                user = new ApplicationUser { UserName = email, Email = email,
                    FullName = string.IsNullOrWhiteSpace(fullName) ? email : fullName.Trim(), EmailConfirmed = true };
                Ensure(await users.CreateAsync(user, password));
            }
            else if (existingUser is null)
            {
                // Created by someone else between the check and here: it was not shown to the operator.
                throw new InvalidOperationException($"'{email}' az önce başka bir işlemle kaydedildi; formu yeniden gönderin.");
            }
            // Existing account: associate only. Do NOT reset password/security stamp or change the profile.
            await catalog.AddMembershipAsync(tenant.Id, email, TenantRole.Owner, ct);
            await transaction.CommitAsync(ct);
            return new Result(tenant, createdNewUser, otherHotels);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            db.ChangeTracker.Clear();
            throw;
        }
    }

    private async Task<IReadOnlyList<LinkedHotel>> LinkedHotelsAsync(string userId, CancellationToken ct) =>
        await db.TenantMemberships.AsNoTracking()
            .Where(m => m.UserId == userId)
            .OrderBy(m => m.Tenant.Name)
            .Select(m => new LinkedHotel(m.TenantId, m.Tenant.Name, m.Tenant.Slug, m.Role, m.IsActive))
            .ToListAsync(ct);

    private static void Ensure(IdentityResult result)
    {
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join(" ", result.Errors.Select(e => e.Description)));
    }
}

// Raised (and the whole creation rolled back) when the owner e-mail already belongs to an account and the
// operator has not explicitly confirmed linking it, or typed a password that would not be used.
// Carries the account's other hotels so the platform console can show them before asking again.
public sealed class ExistingOwnerAccountException(string email,
    IReadOnlyList<TenantOnboardingService.LinkedHotel> otherHotels, bool passwordProvided)
    : InvalidOperationException(passwordProvided
        ? $"'{email}' zaten kayıtlı bir hesaba ait. Bu hesabın mevcut şifresi geçerli kalır; yazdığınız şifre kullanılmaz. Şifre alanını boş bırakıp bağlamayı onaylayın."
        : $"'{email}' zaten kayıtlı bir hesaba ait. Bu hesabı yeni otele sahip olarak bağlamak için açıkça onay verin.")
{
    public string Email { get; } = email;
    public IReadOnlyList<TenantOnboardingService.LinkedHotel> OtherHotels { get; } = otherHotels;
    public bool PasswordProvided { get; } = passwordProvided;
}
