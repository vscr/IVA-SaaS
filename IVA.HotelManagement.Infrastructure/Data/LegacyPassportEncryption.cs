using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Infrastructure.Data;

/// <summary>
/// Heritage: şifreleme öncesi düz metin kaydedilmiş kimlik/pasaport numaralarını (<c>Reservations.PassportNumber</c>) şifreler.
/// SaaS: açılışta otel otel çalışır (<c>TenantJobDispatcher</c>, iş "identity-encryption"; sorgu otel filtresiyle, koruyucu otel
/// bağlamıyla). İdempotent: yalnız şifreli önek taşımayan satırlara dokunur; tür sütunu boşsa numaradan çıkarılıp yazılır.
/// Satır başına <c>ExecuteUpdate</c>: rezervasyonun UpdatedAt'i ve kanal kancası tetiklenmez; değer okunduğundan beri
/// değiştiyse o satır atlanır.
/// </summary>
public static class LegacyPassportEncryption
{
    public static async Task<int> RunAsync(ApplicationDbContext db, ISensitiveDataProtector protector, ILogger logger)
    {
        var legacy = await db.Reservations.AsNoTracking()
            .Where(r => r.PassportNumber != null && r.PassportNumber != ""
                && !r.PassportNumber.StartsWith(PassportProtection.EncryptedPrefix))
            .Select(r => new { r.Id, r.PassportNumber, r.IdentityDocumentType })
            .ToListAsync();
        if (legacy.Count == 0) return 0;
        if (!protector.IsConfigured)
        {
            logger.LogWarning("{Count} rezervasyonda kimlik numarası düz metin duruyor; otel bağlamı olmadan şifrelenemedi.", legacy.Count);
            return 0;
        }

        var done = 0;
        foreach (var row in legacy)
        {
            var encrypted = PassportProtection.Protect(protector, row.PassportNumber);
            var old = row.PassportNumber;
            var type = row.IdentityDocumentType ?? (GuestIdentity.Infer(old!) == GuestIdentity.TurkishIdentity
                ? IVA.HotelManagement.Core.Enums.GuestDocumentType.TurkishIdentity
                : IVA.HotelManagement.Core.Enums.GuestDocumentType.Passport);
            done += await db.Reservations
                .Where(r => r.Id == row.Id && r.PassportNumber == old)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.PassportNumber, encrypted)
                    .SetProperty(r => r.IdentityDocumentType, type));
        }
        if (done > 0) logger.LogInformation("{Count} rezervasyonun kimlik numarası şifrelendi.", done);
        return done;
    }
}
