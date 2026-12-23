namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>
/// Heritage ISensitiveDataProtector (KBS konaklayan belgeleri). SaaS: Heritage'daki platform MasterKey (AES-GCM) yerine
/// otel bazlı ASP.NET DataProtection; değerler başka otelin bağlamında çözülemez. Parmak izi (aynı belgenin tekrar
/// girilmesini önlemek için) otelin kendi rastgele HMAC anahtarıyla, anahtar otelin şifreli entegrasyon kaydında.
/// </summary>
public interface ISensitiveDataProtector
{
    /// <summary>Otel bağlamı çözülmüşse true (koruma otele bağlıdır).</summary>
    bool IsConfigured { get; }
    string Protect(string purpose, string plaintext);
    /// <summary>Çözülemezse <see cref="InvalidOperationException"/>.</summary>
    string Unprotect(string purpose, string protectedValue);
    Task<string> FingerprintAsync(string purpose, string value, CancellationToken ct = default);
}
