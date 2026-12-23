using System.Security.Cryptography;
using System.Text;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services;

/// <summary>
/// Otel bazlı hassas veri koruması (Heritage SensitiveDataProtector'ın SaaS karşılığı). Şifreleme ASP.NET DataProtection ile,
/// amaç anahtarı otel kimliğini içerir: bir otelin şifreli değeri başka otelin bağlamında çözülemez. Çıktı Heritage gibi
/// "enc:v1:" önekli. Parmak izi için her otele ilk kullanımda rastgele 32 baytlık HMAC anahtarı üretilir ve otelin şifreli
/// entegrasyon kaydında (TenantIntegrationCredentials, bölüm <see cref="FingerprintSection"/>) saklanır; aynı anda iki istek
/// anahtar üretirse tekil indeks ikinciyi reddeder ve kayıtlı anahtar okunur.
/// </summary>
public sealed class TenantSensitiveDataProtector(ApplicationDbContext db, IDataProtectionProvider protection) : ISensitiveDataProtector
{
    public const string Prefix = "enc:v1:";
    public const string FingerprintSection = "SensitiveFingerprintKey";

    public bool IsConfigured => db.CurrentTenantId != Guid.Empty;

    private IDataProtector ProtectorFor(string purpose)
    {
        if (!IsConfigured) throw new InvalidOperationException("Otel bağlamı olmadan hassas veri korunamaz.");
        return protection.CreateProtector("IVA.Sensitive", db.CurrentTenantId.ToString("N"), purpose);
    }

    public string Protect(string purpose, string plaintext) => Prefix + ProtectorFor(purpose).Protect(plaintext);

    public string Unprotect(string purpose, string protectedValue)
    {
        if (!protectedValue.StartsWith(Prefix, StringComparison.Ordinal))
            throw new InvalidOperationException("Hassas veri beklenen şifreli biçimde değil.");
        try { return ProtectorFor(purpose).Unprotect(protectedValue[Prefix.Length..]); }
        catch (CryptographicException ex) { throw new InvalidOperationException("Şifreli hassas veri doğrulanamadı.", ex); }
    }

    public async Task<string> FingerprintAsync(string purpose, string value, CancellationToken ct = default)
    {
        using var hmac = new HMACSHA256(await FingerprintKeyAsync(ct));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{purpose}:{value}")));
    }

    private byte[]? _key;

    private async Task<byte[]> FingerprintKeyAsync(CancellationToken ct)
    {
        if (_key != null) return _key;
        var keyProtector = ProtectorFor("fingerprint-key");
        var row = await db.TenantIntegrationCredentials.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Section == FingerprintSection, ct);
        if (row == null)
        {
            var fresh = RandomNumberGenerator.GetBytes(32);
            var entry = db.TenantIntegrationCredentials.Add(new TenantIntegrationCredential
            {
                Section = FingerprintSection,
                ProtectedPayload = keyProtector.Protect(Convert.ToBase64String(fresh))
            });
            try
            {
                await db.SaveChangesAsync(ct);
                return _key = fresh;
            }
            catch (DbUpdateException)
            {
                entry.State = EntityState.Detached;   // başka istek önce yazdı: onun anahtarı geçerli
                row = await db.TenantIntegrationCredentials.AsNoTracking()
                    .FirstAsync(c => c.Section == FingerprintSection, ct);
            }
        }
        try { return _key = Convert.FromBase64String(keyProtector.Unprotect(row.ProtectedPayload)); }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            throw new InvalidOperationException("Otelin belge parmak izi anahtarı çözülemedi (DataProtection anahtarları değişmiş olabilir).", ex);
        }
    }
}
