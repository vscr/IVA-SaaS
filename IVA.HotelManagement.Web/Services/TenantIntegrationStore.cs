using System.Text.Json;
using System.Security.Cryptography;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.Extensions.Configuration;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Web.Services;

// Per-tenant integration secrets entered from the panel, stored encrypted in the DB (one row per
// section). Scoped: reads/writes are tenant-filtered by the DbContext, so a hotel only ever sees its
// own. Read is synchronous so it can back the IOptions<T> factories without sync-over-async.
public sealed class TenantIntegrationStore(ApplicationDbContext db, IDataProtectionProvider protection)
    : IPaymentCredentialArchive, IPaymentProviderSelection
{
    /// <summary>Arşiv bölümü: <c>Iyzico@ref</c>, ileride <c>NestPay@ref</c>. <paramref name="provider"/> ayar değeri ya da ad olabilir.</summary>
    public static string ArchiveSection(string provider, string accountRef) =>
        PaymentProviders.Name(PaymentProviders.FromName(provider) ?? PaymentProviders.Iyzico) + "@" + accountRef;

    public static string IyzicoArchiveSection(string accountRef) => ArchiveSection(PaymentProviders.Iyzico, accountRef);

    public T? ReadArchived<T>(string provider, string accountRef) where T : class
    {
        try { return Read<T>(ArchiveSection(provider, accountRef)); }
        catch (IntegrationCredentialException) { return null; }
    }

    // Sağlayıcı seçimi gizli değildir ama otel ayarıdır: otel bağlamındaki SiteSettings satırından okunur (yalnız platform yazar).
    public string? ReadSelectedProvider() =>
        db.SiteSettings.AsNoTracking().Where(s => s.Key == PaymentProviders.SettingKey).Select(s => s.Value).FirstOrDefault();

    private IDataProtector Protector(string section) => protection.CreateProtector("TenantIntegration:" + section);

    // Decrypted section options, or null if the tenant has none saved (caller falls back to config).
    public T? Read<T>(string section) where T : class
    {
        var row = db.TenantIntegrationCredentials.AsNoTracking().FirstOrDefault(c => c.Section == section);
        if (row is null) return null;
        try
        {
            if (string.IsNullOrWhiteSpace(row.ProtectedPayload)) throw new IntegrationCredentialException();
            return JsonSerializer.Deserialize<T>(Protector(section).Unprotect(row.ProtectedPayload))
                ?? throw new IntegrationCredentialException();
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException or ArgumentException)
        {
            throw new IntegrationCredentialException();
        }
    }

    // Keep the recovery page available, but never fall back to deployment credentials on corruption.
    public ChannexOptions ResolveChannexOptions(IConfiguration configuration, ITenantContext tenant)
    {
        try { return Read<ChannexOptions>("Channex") ?? TenantIntegrationOptions.Read<ChannexOptions>(configuration, tenant, "Channex"); }
        catch (IntegrationCredentialException) { return new ChannexOptions(); }
    }

    // Shared guest badges and legal drafts must read the same tenant selection as the provider factory.
    public PaymentSettings ResolvePaymentOptions(IConfiguration configuration, ITenantContext tenant)
    {
        var options = TenantIntegrationOptions.Read<PaymentSettings>(configuration, tenant, "Payment");
        if (ReadSelectedProvider() is { } selected)
            options.ActiveProvider = PaymentProviders.FromName(PaymentProviders.Normalize(selected)) is { } known
                ? PaymentProviders.Name(known) : PaymentProviders.Normalize(selected);
        return options;
    }

    public const string NestPaySection = PaymentProviders.NestPayName;
    public NestPaySettings ResolveNestPayOptions(IConfiguration configuration, ITenantContext tenant)
    {
        try { return Read<NestPaySettings>(NestPaySection) ?? TenantIntegrationOptions.Read<NestPaySettings>(configuration, tenant, NestPaySection); }
        catch (IntegrationCredentialException) { return new NestPaySettings(); }
    }

    public const string IyzicoSection = PaymentProviders.IyzicoName;

    // Platformdan girilen bilgi önceliklidir. Bozuk kayıtta dağıtım ayarına düşülmez: ödeme kapalı kalır.
    public IyzicoSettings ResolveIyzicoOptions(IConfiguration configuration, ITenantContext tenant)
    {
        try { return Read<IyzicoSettings>(IyzicoSection) ?? TenantIntegrationOptions.Read<IyzicoSettings>(configuration, tenant, IyzicoSection); }
        catch (IntegrationCredentialException) { return new IyzicoSettings(); }
    }

    public bool Has(string section) =>
        db.TenantIntegrationCredentials.AsNoTracking().Any(c => c.Section == section);

    public async Task SaveAsync<T>(string section, T value, CancellationToken ct = default) where T : class
    {
        var payload = Protector(section).Protect(JsonSerializer.Serialize(value));
        var row = await db.TenantIntegrationCredentials.FirstOrDefaultAsync(c => c.Section == section, ct);
        if (row is null)
            db.TenantIntegrationCredentials.Add(new TenantIntegrationCredential { Section = section, ProtectedPayload = payload });
        else
        {
            row.ProtectedPayload = payload;
            row.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
    }

    // Tenant administrators own connection/runtime settings, but the webhook secret is platform-owned.
    // Even a forged form field cannot replace or clear it through the tenant endpoint.
    public async Task SaveChannexTenantSettingsAsync(ChannexOptions value, CancellationToken ct = default)
        => await SaveChannexTenantSettingsAsync(value, null, ct);

    public async Task SaveChannexTenantSettingsAsync(ChannexOptions value, string? serverResolvedSecret,
        CancellationToken ct = default)
    {
        ChannexOptions? current = null;
        try { current = Read<ChannexOptions>("Channex"); }
        catch (IntegrationCredentialException) { }
        value.WebhookSecret = current?.WebhookSecret ?? serverResolvedSecret ?? string.Empty;
        await SaveAsync("Channex", value, ct);
    }

    // Called by the platform activation flow and by the guarded environment-switch rotation below.
    public Task SaveChannexPlatformSettingsAsync(ChannexOptions value, CancellationToken ct = default) =>
        SaveAsync("Channex", value, ct);

    // The old environment's remote webhook may remain active. A fresh secret makes its notifications
    // fail authentication even when both environments happen to use the same property UUID.
    public async Task RotateChannexWebhookSecretAsync(CancellationToken ct = default)
    {
        if (db.Database.IsRelational() && db.Database.CurrentTransaction == null)
            throw new InvalidOperationException("Webhook anahtarı yalnız ortam değişiminin transaction'ı içinde yenilenir.");
        var options = Read<ChannexOptions>("Channex")
            ?? throw new InvalidOperationException("Channex bağlantısı kaydedilmeden webhook anahtarı yenilenemez.");
        options.WebhookSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        await SaveChannexPlatformSettingsAsync(options, ct);
    }
}

public sealed class IntegrationCredentialException() : Exception(
    "Kayıtlı bağlantı bilgileri okunamadı; senkronizasyon durduruldu. Veri koruma anahtarlarını geri yükleyin veya API anahtarı ve Property ID bilgilerini yeniden kaydedin.");
