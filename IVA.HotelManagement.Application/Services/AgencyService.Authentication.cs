using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

public static class AgencyPasswordRules
{
    public const string Help = "Şifre 12–128 karakter olmalı; büyük harf, küçük harf ve rakam içermelidir.";
    public static bool Valid(string? password) => password is { Length: >= 12 and <= 128 }
        && password.Any(char.IsUpper) && password.Any(char.IsLower) && password.Any(char.IsDigit);
}

public partial class AgencyService
{
    private static readonly PasswordHasher<AgencyUser> Passwords = new();
    private static readonly AgencyUser DummyUser = new();
    private static readonly string DummyHash = Passwords.HashPassword(DummyUser, Guid.NewGuid().ToString("N"));
    public static string NormalizePhone(string phone) => phone.Replace(" ", "").Replace("-", "").Replace("(", "").Replace(")", "");

    // Credential mutations are serialized per hotel, then with the existing agency gate.
    // This also prevents normalized duplicate creation and lost concurrent failed-attempt counters.
    private Task<T> Credentials<T>(Func<Task<T>> work) => AgencyAccessLock.RunAsync(_context, 0, work);

    public Task<(AgencyDto? Agency, AgencyUserDto? User)> LoginAsync(string phone, string password)
    {
        if (string.IsNullOrWhiteSpace(phone) || phone.Length > 64 || string.IsNullOrEmpty(password) || password.Length > 128)
            return Task.FromResult<(AgencyDto?, AgencyUserDto?)>((null, null));
        return Credentials<(AgencyDto?, AgencyUserDto?)>(async () =>
        {
            var normalized = NormalizePhone(phone);
            var candidates = await _context.AgencyUsers.AsNoTracking().Where(u => u.IsActive && u.Agency.IsActive).ToListAsync();
            var matches = candidates.Where(u => NormalizePhone(u.Phone) == normalized).Take(2).ToList();
            if (matches.Count != 1)
            {
                Passwords.VerifyHashedPassword(DummyUser, DummyHash, password);
                return (null, null);
            }
            var candidate = matches[0];
            return await AgencyAccessLock.RunAsync<(AgencyDto?, AgencyUserDto?)>(_context, candidate.AgencyId, async () =>
            {
                var user = await _context.AgencyUsers.Include(u => u.Agency).SingleOrDefaultAsync(u => u.Id == candidate.Id);
                if (user == null) return (null, null);
                await _context.Entry(user).ReloadAsync();
                await _context.Entry(user.Agency).ReloadAsync();
                var now = _clock.GetUtcNow().UtcDateTime;
                if (!user.IsActive || !user.Agency.IsActive || user.PasswordHash == null || user.LockoutEndUtc > now)
                {
                    Passwords.VerifyHashedPassword(DummyUser, DummyHash, password);
                    return (null, null);
                }
                var verified = Passwords.VerifyHashedPassword(user, user.PasswordHash, password);
                if (verified == PasswordVerificationResult.Failed)
                {
                    if (user.LockoutEndUtc != null) { user.AccessFailedCount = 0; user.LockoutEndUtc = null; }
                    user.AccessFailedCount++;
                    if (user.AccessFailedCount >= 5)
                    {
                        user.AccessFailedCount = 0; user.LockoutEndUtc = now.AddMinutes(15);
                        user.SecurityStamp = Guid.NewGuid().ToString("N");
                    }
                    await _context.SaveChangesAsync();
                    return (null, null);
                }
                if (verified == PasswordVerificationResult.SuccessRehashNeeded)
                    user.PasswordHash = Passwords.HashPassword(user, password);
                user.AccessFailedCount = 0; user.LockoutEndUtc = null;
                await _context.SaveChangesAsync();
                if (_context.Database.IsRelational())
                {
                    await _context.Agencies.Where(a => a.Id == user.AgencyId).ExecuteUpdateAsync(set => set
                        .SetProperty(a => a.LastLoginAt, a => a.LastLoginAt == null || a.LastLoginAt < now ? now : a.LastLoginAt));
                    await _context.Entry(user.Agency).ReloadAsync();
                }
                else
                {
                    if (user.Agency.LastLoginAt == null || user.Agency.LastLoginAt < now) user.Agency.LastLoginAt = now;
                    await _context.SaveChangesAsync();
                }
                return (MapToDto(user.Agency), AuthUser(user));
            });
        });
    }

    public async Task<AgencyUserDto?> ValidateSessionAsync(int agencyId, int userId, string securityStamp)
    {
        if (string.IsNullOrEmpty(securityStamp)) return null;
        var user = await _context.AgencyUsers.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId && u.AgencyId == agencyId
            && u.IsActive && u.Agency.IsActive && u.PasswordHash != null && u.SecurityStamp == securityStamp);
        return user == null ? null : AuthUser(user);
    }

    public Task<(bool Success, string? Error)> SetPasswordAsync(int agencyId, int userId, string password) =>
        Credentials(() => AgencyAccessLock.RunAsync<(bool, string?)>(_context, agencyId, async () =>
        {
            if (!AgencyPasswordRules.Valid(password)) return (false, AgencyPasswordRules.Help);
            var user = await _context.AgencyUsers.SingleOrDefaultAsync(u => u.Id == userId && u.AgencyId == agencyId);
            if (user == null) return (false, "Kullanıcı bulunamadı.");
            await _context.Entry(user).ReloadAsync();
            user.PasswordHash = Passwords.HashPassword(user, password);
            user.SecurityStamp = Guid.NewGuid().ToString("N"); user.AccessFailedCount = 0; user.LockoutEndUtc = null;
            await _context.SaveChangesAsync(); return (true, null);
        }));

    public Task<bool> RevokeSessionsAsync(int agencyId, int userId) =>
        Credentials(() => AgencyAccessLock.RunAsync(_context, agencyId, async () =>
        {
            var user = await _context.AgencyUsers.SingleOrDefaultAsync(u => u.Id == userId && u.AgencyId == agencyId);
            if (user == null) return false;
            await _context.Entry(user).ReloadAsync(); user.SecurityStamp = Guid.NewGuid().ToString("N");
            await _context.SaveChangesAsync(); return true;
        }));

    public Task<(bool Success, string? Error)> AddUserAsync(int agencyId, AgencyUserCreateDto dto) =>
        Credentials(() => AgencyAccessLock.RunAsync<(bool, string?)>(_context, agencyId, async () =>
        {
            if (string.IsNullOrWhiteSpace(dto.Name) || dto.Name.Trim().Length > 200) return (false, "Kullanıcı adı 1–200 karakter olmalıdır.");
            if (string.IsNullOrWhiteSpace(dto.Phone) || dto.Phone.Trim().Length > 20) return (false, "Telefon numarası 1–20 karakter olmalıdır.");
            if (!AgencyPasswordRules.Valid(dto.Password)) return (false, AgencyPasswordRules.Help);
            if (!await _context.Agencies.AnyAsync(a => a.Id == agencyId)) return (false, "Acente bulunamadı.");
            var normalized = NormalizePhone(dto.Phone);
            if ((await _context.AgencyUsers.AsNoTracking().Select(u => u.Phone).ToListAsync()).Any(p => NormalizePhone(p) == normalized))
                return (false, "Bu telefon numarası zaten kayıtlı.");
            var user = new AgencyUser { AgencyId = agencyId, Name = dto.Name.Trim(), Phone = dto.Phone.Trim(), IsActive = dto.IsActive };
            user.PasswordHash = Passwords.HashPassword(user, dto.Password);
            _context.AgencyUsers.Add(user); await _context.SaveChangesAsync(); return (true, null);
        }));

    public Task<(bool Success, string? Error)> RemoveUserAsync(int userId) => Credentials<(bool, string?)>(async () =>
    {
        var agencyId = await _context.AgencyUsers.Where(u => u.Id == userId).Select(u => (int?)u.AgencyId).SingleOrDefaultAsync();
        if (agencyId == null) return (false, "Kullanıcı bulunamadı.");
        return await AgencyAccessLock.RunAsync<(bool, string?)>(_context, agencyId.Value, async () =>
        {
            var user = await _context.AgencyUsers.SingleOrDefaultAsync(u => u.Id == userId);
            if (user == null) return (false, "Kullanıcı bulunamadı.");
            _context.AgencyUsers.Remove(user); await _context.SaveChangesAsync(); return (true, null);
        });
    });

    private static AgencyUserDto AuthUser(AgencyUser user) => new()
    { Id = user.Id, AgencyId = user.AgencyId, Name = user.Name, Phone = user.Phone, IsActive = user.IsActive,
        HasPassword = user.PasswordHash != null, SecurityStamp = user.SecurityStamp };
}
