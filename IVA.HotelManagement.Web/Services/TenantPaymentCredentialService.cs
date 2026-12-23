using System.Net;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IVA.HotelManagement.Web.Services;

public sealed record TenantPaymentStatus(bool Configured, bool Enabled, bool Unreadable, bool StoredOnPlatform, string Environment, string? ApiKeyEnding,
    IReadOnlyList<PaymentCredentialAudit> History)
{
    /// <summary>Otelin seçtiği sağlayıcı (<c>payment_provider</c>; yoksa iyzico).</summary>
    public string Provider { get; init; } = PaymentProviders.Iyzico;
    /// <summary>Anahtarlar kayıtlı mı (açık ya da duraklatılmış). Anahtarın kendisi bu kayıtta yoktur.</summary>
    public bool HasKeys { get; init; }
    public string? Bank { get; init; }
    public string? BankName { get; init; }
    public bool HasApiUser { get; init; }
    public string? LiveReadiness { get; init; }
    public IReadOnlyDictionary<string, IVA.HotelManagement.Infrastructure.Services.NestPay.NestPayBank> Banks { get; init; }
        = new Dictionary<string, IVA.HotelManagement.Infrastructure.Services.NestPay.NestPayBank>();
    /// <summary>Kartla ödeme duraklatılmış: anahtarlar var, yeni ödeme kapalı. Alınmış ödemelerin iadesi çalışır.</summary>
    public bool Paused => HasKeys && !Enabled && !Unreadable;
    public PaymentCredentialAudit? LastChange => History.Count > 0 ? History[0] : null;
}

public sealed record PaymentCredentialActor(string Source, string? UserId, string Email);

/// <summary>
/// Otelin iyzico bilgileri: yalnız platform yöneticisi girer (Sanal POS tasarımı §6, 16.11.2026); otel sahibi yalnız
/// kartla ödemeyi şifresiyle duraklatır / yeniden açar (<see cref="SetEnabledAsync"/>), anahtar görmez ve değiştirmez. Her işlem o otelin bağlamında
/// çalışır ve şifreli saklanır. Adres serbest değildir: gizli anahtar yalnız iki resmî iyzico ortamından birine gider.
/// </summary>
public sealed partial class TenantPaymentCredentialService(IServiceScopeFactory scopes, IConfiguration configuration,
    IIyzicoCredentialVerifier verifier, ILogger<TenantPaymentCredentialService> logger)
{
    public const string Sandbox = "sandbox";
    public const string Live = "live";
    private const string SandboxUrl = "https://sandbox-api.iyzipay.com";
    private const string LiveUrl = "https://api.iyzipay.com";
    private const int MaxKeyLength = 256;
    private const int HistorySize = 5;

    public async Task<TenantPaymentStatus> GetStatusAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        await BindAsync(scope.ServiceProvider, tenantId, ct);
        var store = scope.ServiceProvider.GetRequiredService<TenantIntegrationStore>();
        if (PaymentProviders.Normalize(store.ReadSelectedProvider()) == PaymentProviders.NestPay)
            return await GetNestPayStatusAsync(scope.ServiceProvider, store, ct);
        var effective = store.ResolveIyzicoOptions(configuration, scope.ServiceProvider.GetRequiredService<ITenantContext>());
        var stored = store.Has(Section);
        var unreadable = false;
        try { store.Read<IyzicoSettings>(Section); }
        catch (IntegrationCredentialException) { unreadable = true; }
        var history = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().PaymentCredentialAudits.AsNoTracking()
            .OrderByDescending(a => a.OccurredAt).ThenByDescending(a => a.Id).Take(HistorySize).ToListAsync(ct);
        return new TenantPaymentStatus(IsConfigured(effective), effective.IsEnabled, unreadable, stored,
            effective.BaseUrl == LiveUrl ? Live : Sandbox, Ending(effective.ApiKey), history)
        {
            Provider = PaymentProviders.Normalize(scope.ServiceProvider.GetRequiredService<TenantIntegrationStore>().ReadSelectedProvider()),
            HasKeys = !unreadable && HasKeys(effective),
            Banks = scope.ServiceProvider.GetRequiredService<IVA.HotelManagement.Infrastructure.Services.NestPay.NestPayBankCatalog>().Banks
        };
    }

    /// <summary>
    /// Otel sahibinin "Kartla ödemeyi duraklat / yeniden aç" anahtarı: anahtarlara ve ortama dokunmaz, yalnız yeni ödemeyi
    /// durdurur ya da yeniden açar. Alınmış ödemelerin iadesi duraklatılmışken de çalışır. Denetim satırı ve bildirim
    /// e-postası platform değişikliğiyle aynıdır.
    /// </summary>
    public async Task SetEnabledAsync(Guid tenantId, bool enabled, PaymentCredentialActor actor, CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        await BindAsync(scope.ServiceProvider, tenantId, ct);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(t => t.Id == tenantId, ct);
        if (!ModuleKeys.ReadAllowed(tenant.AllowedModulesJson).Contains(ModuleKeys.OnlinePayment))
            throw new InvalidOperationException("Kartla ödeme paketinizde yok.");

        var store = scope.ServiceProvider.GetRequiredService<TenantIntegrationStore>();
        if (PaymentProviders.Normalize(store.ReadSelectedProvider()) == PaymentProviders.NestPay)
        {
            await SetNestPayEnabledAsync(scope.ServiceProvider, store, db, tenant, enabled, actor, ct);
            return;
        }
        try { store.Read<IyzicoSettings>(Section); }
        catch (IntegrationCredentialException)
        { throw new InvalidOperationException("Kayıtlı POS bilgileri okunamadı. Düzeltmek için IVA destek ile iletişime geçin."); }
        var previous = store.ResolveIyzicoOptions(configuration, scope.ServiceProvider.GetRequiredService<ITenantContext>());
        if (!HasKeys(previous))
            throw new InvalidOperationException("POS bilgileriniz henüz girilmemiş. Kurulum için IVA destek ile iletişime geçin.");
        if (previous.IsEnabled == enabled) return;

        var environment = previous.BaseUrl == LiveUrl ? Live : Sandbox;
        db.PaymentCredentialAudits.Add(new PaymentCredentialAudit
        {
            Source = actor.Source,
            ActorUserId = actor.UserId,
            ActorEmail = actor.Email,
            Environment = environment,
            Enabled = enabled,
            ApiKeyEnding = Ending(previous.ApiKey),
            EnabledChanged = true
        });
        await store.SaveAsync(Section, new IyzicoSettings
            { ApiKey = previous.ApiKey, SecretKey = previous.SecretKey, BaseUrl = previous.BaseUrl, IsEnabled = enabled }, ct);

        await NotifyAsync(scope.ServiceProvider, db, tenant, actor, environment, enabled, false, ct);
    }

    // Boş bırakılan anahtar mevcut değeri korur; form kayıtlı anahtarı hiçbir zaman geri göstermez.
    // iyzico kurulumu; NestPay kendi alanlarıyla kaydedilir.
    public async Task SaveAsync(Guid tenantId, string? apiKey, string? secretKey, string? environment, bool enabled, bool confirmLive,
        PaymentCredentialActor actor, CancellationToken ct = default, string? provider = null)
    {
        var selected = PaymentProviders.Normalize(provider);
        if (selected != PaymentProviders.Iyzico)
            throw new ArgumentException(selected == PaymentProviders.NestPay
                ? "NestPay bilgilerini banka ve mağaza alanlarıyla kaydedin."
                : "Geçerli bir ödeme sağlayıcısı seçin.");
        var baseUrl = environment switch
        {
            Sandbox => SandboxUrl,
            Live => LiveUrl,
            _ => throw new ArgumentException("Geçerli bir iyzico ortamı seçin.")
        };
        apiKey = apiKey?.Trim();
        secretKey = secretKey?.Trim();
        if (apiKey?.Length > MaxKeyLength || secretKey?.Length > MaxKeyLength)
            throw new ArgumentException("Anahtar değeri çok uzun.");

        await using var scope = scopes.CreateAsyncScope();
        await BindAsync(scope.ServiceProvider, tenantId, ct);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(t => t.Id == tenantId, ct);
        if (!ModuleKeys.ReadAllowed(tenant.AllowedModulesJson).Contains(ModuleKeys.OnlinePayment))
            throw new InvalidOperationException("Önce bu otelin paketinde online ödemeyi açın.");

        var store = scope.ServiceProvider.GetRequiredService<TenantIntegrationStore>();
        IyzicoSettings? current = null;
        try { current = store.Read<IyzicoSettings>(Section); }
        catch (IntegrationCredentialException) { }
        var previous = store.ResolveIyzicoOptions(configuration, scope.ServiceProvider.GetRequiredService<ITenantContext>());
        var next = new IyzicoSettings
        {
            ApiKey = string.IsNullOrEmpty(apiKey) ? current?.ApiKey ?? "" : apiKey,
            SecretKey = string.IsNullOrEmpty(secretKey) ? current?.SecretKey ?? "" : secretKey,
            BaseUrl = baseUrl,
            IsEnabled = enabled
        };
        if (enabled && !IsConfigured(next))
            throw new ArgumentException("Online ödemeyi açmak için API anahtarı ve gizli anahtar gereklidir.");

        var keysChanged = next.ApiKey != previous.ApiKey || next.SecretKey != previous.SecretKey;
        var environmentChanged = next.BaseUrl != previous.BaseUrl;
        var enabledChanged = next.IsEnabled != previous.IsEnabled;
        var providerSetting = await db.SiteSettings.FirstOrDefaultAsync(s => s.Key == PaymentProviders.SettingKey, ct);
        var providerChanged = PaymentProviders.Normalize(providerSetting?.Value) != selected || providerSetting == null;
        if (!keysChanged && !environmentChanged && !enabledChanged && current != null && !providerChanged) return;

        if (baseUrl == LiveUrl && previous.BaseUrl != LiveUrl && !confirmLive)
            throw new ArgumentException("Canlı ortama geçiş gerçek kart çekimi başlatır; geçişi onaylayın.");
        if ((keysChanged || environmentChanged) && next.ApiKey.Length > 0 && next.SecretKey.Length > 0
            && await verifier.CheckAsync(next, ct) is { } rejected)
            throw new ArgumentException(rejected);

        // Eski ödemelerin iadesi ve doğrulaması alındıkları hesapla yapılır: önceki hesap silinmez, yeni ödemeye kapanır.
        if (IyzicoPaymentService.AccountRefFor(previous) is { } previousRef && previousRef != IyzicoPaymentService.AccountRefFor(next)
            && previous.SecretKey.Length > 0)
            await store.SaveAsync(TenantIntegrationStore.IyzicoArchiveSection(previousRef),
                new IyzicoSettings { ApiKey = previous.ApiKey, SecretKey = previous.SecretKey, BaseUrl = previous.BaseUrl, IsEnabled = false }, ct);

        db.PaymentCredentialAudits.Add(new PaymentCredentialAudit
        {
            Source = actor.Source,
            ActorUserId = actor.UserId,
            ActorEmail = actor.Email,
            Environment = environment!,
            Enabled = enabled,
            ApiKeyEnding = Ending(next.ApiKey),
            KeysChanged = keysChanged,
            EnvironmentChanged = environmentChanged,
            EnabledChanged = enabledChanged
        });
        // Seçim açıkça yazılır: ayar yoksa da iyzico sayılırdı, ama kaydedilmiş seçim platformun kararını gösterir.
        if (providerSetting == null)
            db.SiteSettings.Add(new SiteSetting { Key = PaymentProviders.SettingKey, Value = selected });
        else if (providerSetting.Value != selected)
        {
            providerSetting.Value = selected;
            providerSetting.UpdatedAt = DateTime.UtcNow;
        }
        await store.SaveAsync(Section, next, ct); // tek SaveChanges: kayıt, seçim ve denetim satırı birlikte yazılır

        await NotifyAsync(scope.ServiceProvider, db, tenant, actor, environment!, enabled, keysChanged, ct);
    }

    // Bildirim gitmese de değişiklik geçerlidir (otelin e-postası kapalı olabilir); denetim kaydı her durumda vardır.
    private async Task NotifyAsync(IServiceProvider services, ApplicationDbContext db, Tenant tenant, PaymentCredentialActor actor,
        string environment, bool enabled, bool keysChanged, CancellationToken ct)
    {
        try
        {
            var email = services.GetRequiredService<IEmailService>();
            if (!await email.IsEnabledAsync()) return;
            var owners = await db.TenantMemberships.AsNoTracking()
                .Where(m => m.TenantId == tenant.Id && m.Role == TenantRole.Owner && m.User.Email != null)
                .Select(m => m.User.Email!).ToListAsync(ct);
            var platform = configuration.GetSection("Platform:Owners").Get<string[]>() ?? [];
            var body = $"<p>{WebUtility.HtmlEncode(tenant.Name)} otelinin ödeme ayarları değiştirildi.</p>"
                + $"<p>Değiştiren: {WebUtility.HtmlEncode(actor.Email)}<br>Ortam: {(environment == Live || environment == "nestpay-live" ? "Canlı" : "Test")}<br>"
                + $"Kartla ödeme: {(enabled ? "Açık" : "Kapalı")}<br>Anahtar değişti: {(keysChanged ? "Evet" : "Hayır")}</p>"
                + "<p>Bu değişikliği siz yapmadıysanız hemen IVA Platform yöneticisiyle iletişime geçin.</p>";
            foreach (var recipient in owners.Concat(platform).Distinct(StringComparer.OrdinalIgnoreCase))
                await email.SendEmailAsync(recipient, recipient, "Ödeme ayarları değiştirildi", body);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Ödeme ayarı bildirimi gönderilemedi. TenantId={TenantId}, ErrorType={ErrorType}", tenant.Id, ex.GetType().Name);
        }
    }

    private const string Section = TenantIntegrationStore.IyzicoSection;

    private static string? Ending(string? key) => key is { Length: >= 8 } ? key[^4..] : null;

    private static bool HasKeys(IyzicoSettings settings) =>
        !string.IsNullOrWhiteSpace(settings.ApiKey) && !string.IsNullOrWhiteSpace(settings.SecretKey)
        && new IyzicoPaymentService(Options.Create(new IyzicoSettings
            { ApiKey = settings.ApiKey, SecretKey = settings.SecretKey, BaseUrl = settings.BaseUrl, IsEnabled = true })).IsConfigured;

    private static bool IsConfigured(IyzicoSettings settings) =>
        new IyzicoPaymentService(Options.Create(settings)).IsConfigured;

    private static async Task BindAsync(IServiceProvider services, Guid tenantId, CancellationToken ct)
    {
        var tenant = services.GetRequiredService<ITenantContext>();
        if (!tenant.IsResolved)
            await services.GetRequiredService<TenantAccessService>().InitializePlatformAsync(tenantId, ct);
        else if (tenant.Tenant.Id != tenantId)
            throw new InvalidOperationException("Platform ödeme işlemi farklı tenant bağlamında çalıştırılamaz.");
    }
}
