namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>
/// Otelin Jandarma KBS bağlantı bilgileri (Heritage site ayarlarındaki <c>kbs_*</c> anahtarları). SaaS: otelin şifreli entegrasyon
/// kaydında tek satır; yetkili T.C. ve şifre ekranda geri gösterilmez.
/// </summary>
public interface IKbsSettingsStore
{
    /// <summary>Kayıt yoksa boş ayar (kapalı). Kayıt okunamazsa (anahtar kaybı) kapalı ayar ve <see cref="KbsSettings.Unreadable"/>.</summary>
    Task<KbsSettings> GetAsync(CancellationToken ct = default);
    Task SaveAsync(KbsSettings settings, CancellationToken ct = default);
}

public sealed class KbsSettings
{
    public bool Enabled { get; set; }
    /// <summary>Rezervasyon "Giriş Yapıldı" olunca konaklayanların KBS girişi otomatik (çıkış KBS açıksa her zaman otomatik).</summary>
    public bool AutoNotify { get; set; }
    public string FacilityCode { get; set; } = string.Empty;
    public string AuthorizedIdentity { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool Unreadable { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsReady => Enabled && FacilityCode.Length == 6 && AuthorizedIdentity.Length == 11 && Password.Length > 0;
}
