using System.Net.Mail;
using System.Security.Cryptography;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services.GoogleSheets;

public sealed record GoogleSheetsAccount(string Email, string PrivateKey)
{
    public override string ToString() => nameof(GoogleSheetsAccount);
}
public sealed record GoogleSheetsCredentialInfo(bool Saved, string? Email);

/// <summary>Vision ile aynı otel amaçlı DataProtection deseni; dosya yolu ve dağıtım kimliğine geri dönüş yok.</summary>
public sealed class TenantGoogleSheetsCredentialStore(ApplicationDbContext db, ISensitiveDataProtector protector)
{
    public const string Section = "GoogleSheets";
    private const string Purpose = "sheets:service-account:v1";
    public const int MaxJsonLength = 50 * 1024;
    public const string Invalid = "GOOGLE_SHEETS_CREDENTIAL_INVALID";

    public static GoogleSheetsAccount Parse(string? json)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(json) || json.Length > MaxJsonLength) throw new FormatException();
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.GetProperty("type").GetString() != "service_account") throw new FormatException();
            var email = root.GetProperty("client_email").GetString() ?? "";
            var key = root.GetProperty("private_key").GetString() ?? "";
            if (email.Length > 254 || !MailAddress.TryCreate(email, out var address) || address.Address != email) throw new FormatException();
            using var rsa = RSA.Create();
            rsa.ImportFromPem(key);
            if (rsa.KeySize < 2048 || rsa.ExportParameters(true).D == null) throw new FormatException();
            // Doğrulamanın kabul ettiği okunabilir RSA anahtarı, Auth istemcisinin beklediği PKCS#8'e normalleştirilir.
            return new GoogleSheetsAccount(email, rsa.ExportPkcs8PrivateKeyPem());
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException or CryptographicException or FormatException)
        { throw new InvalidOperationException(Invalid); }
    }

    public async Task SaveAsync(string json, CancellationToken ct = default)
    {
        var account = Parse(json);
        var encrypted = protector.Protect(Purpose, JsonSerializer.Serialize(account));
        var row = await db.TenantIntegrationCredentials.FirstOrDefaultAsync(r => r.Section == Section, ct);
        if (row == null) db.TenantIntegrationCredentials.Add(new TenantIntegrationCredential { Section = Section, ProtectedPayload = encrypted });
        else { row.ProtectedPayload = encrypted; row.UpdatedAt = DateTime.UtcNow; }
        await db.SaveChangesAsync(ct);
    }

    public async Task<GoogleSheetsAccount?> ReadAsync(CancellationToken ct = default)
    {
        var row = await db.TenantIntegrationCredentials.AsNoTracking().FirstOrDefaultAsync(r => r.Section == Section, ct);
        if (row == null) return null;
        try { return JsonSerializer.Deserialize<GoogleSheetsAccount>(protector.Unprotect(Purpose, row.ProtectedPayload)); }
        catch (Exception e) when (e is InvalidOperationException or JsonException) { return null; }
    }

    public async Task<GoogleSheetsCredentialInfo> InfoAsync(CancellationToken ct = default)
    {
        var saved = await db.TenantIntegrationCredentials.AnyAsync(r => r.Section == Section, ct);
        return new(saved, (await ReadAsync(ct))?.Email);
    }

    public async Task RemoveAsync(CancellationToken ct = default)
    {
        var row = await db.TenantIntegrationCredentials.FirstOrDefaultAsync(r => r.Section == Section, ct);
        if (row == null) return;
        db.TenantIntegrationCredentials.Remove(row);
        await db.SaveChangesAsync(ct);
    }
}
