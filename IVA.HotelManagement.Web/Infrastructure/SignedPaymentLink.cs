using System.Globalization;
using Microsoft.AspNetCore.DataProtection;

namespace IVA.HotelManagement.Web.Infrastructure;

/// <summary>Tenant and reservation bound, time limited TRY payment amount.</summary>
public static class SignedPaymentLink
{
    private const string Purpose = "IVA.SaaS.PaymentLink.v1";
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(60);

    public static string Create(IDataProtectionProvider provider, Guid tenantId, int reservationId, decimal amount, DateTimeOffset now, string currency = "TRY")
    {
        if (tenantId == Guid.Empty || reservationId <= 0 || !ValidAmount(amount) || currency is not ("TRY" or "USD" or "EUR"))
            throw new ArgumentException("Geçersiz ödeme bağlantısı tutarı veya kapsamı.");
        var payload = string.Join('|', tenantId.ToString("N"), reservationId.ToString(CultureInfo.InvariantCulture),
            amount.ToString("0.00", CultureInfo.InvariantCulture), currency,
            now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        return provider.CreateProtector(Purpose).Protect(payload);
    }

    public static decimal? Read(IDataProtectionProvider provider, Guid tenantId, int reservationId, string? token, DateTimeOffset now, string currency = "TRY")
    {
        if (tenantId == Guid.Empty || reservationId <= 0 || string.IsNullOrWhiteSpace(token) || token.Length > 4096)
            return null;
        try
        {
            var parts = provider.CreateProtector(Purpose).Unprotect(token).Split('|');
            // Four fields are pre-FX TRY links; keep them valid through this release.
            if (parts.Length is not (4 or 5) || parts[0] != tenantId.ToString("N")
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id != reservationId
                || !decimal.TryParse(parts[2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount)
                || !ValidAmount(amount)
                || (parts.Length == 4 ? currency != "TRY" : parts[3] != currency)
                || !long.TryParse(parts[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var issued))
                return null;
            var issuedAt = DateTimeOffset.FromUnixTimeSeconds(issued);
            return issuedAt <= now && now - issuedAt < Lifetime ? amount : null;
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    public static bool ValidAmount(decimal amount) => amount is >= 1m and <= 100_000_000m && decimal.Round(amount, 2) == amount;
}
