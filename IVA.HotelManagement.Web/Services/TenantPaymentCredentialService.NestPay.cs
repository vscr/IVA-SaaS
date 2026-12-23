using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.NestPay;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace IVA.HotelManagement.Web.Services;

public sealed partial class TenantPaymentCredentialService
{
    private NestPayPaymentService NestPay(IServiceProvider services, NestPaySettings settings) =>
        new(Options.Create(settings), services.GetRequiredService<NestPayBankCatalog>(), services.GetRequiredService<INestPayStatusQuery>());

    private async Task<TenantPaymentStatus> GetNestPayStatusAsync(IServiceProvider services, TenantIntegrationStore store, CancellationToken ct)
    {
        var effective = store.ResolveNestPayOptions(configuration, services.GetRequiredService<ITenantContext>());
        var unreadable = false;
        try { store.Read<NestPaySettings>(TenantIntegrationStore.NestPaySection); }
        catch (IntegrationCredentialException) { unreadable = true; }
        var history = await services.GetRequiredService<ApplicationDbContext>().PaymentCredentialAudits.AsNoTracking()
            .OrderByDescending(a => a.OccurredAt).ThenByDescending(a => a.Id).Take(HistorySize).ToListAsync(ct);
        var catalog = services.GetRequiredService<NestPayBankCatalog>();
        return new(NestPay(services, effective).IsConfigured, effective.IsEnabled, unreadable,
            store.Has(TenantIntegrationStore.NestPaySection), effective.Environment, StoreEnding(effective.StoreNo), history)
        {
            Provider = PaymentProviders.NestPay, HasKeys = !unreadable && NestPay(services, effective).HasKeys,
            Bank = effective.Bank, BankName = catalog.Find(effective.Bank)?.Name, Banks = catalog.Banks,
            LiveReadiness = catalog.IsVerified(effective) && NestPay(services, effective).HasApiCredentials
                ? "Canlı kapısı: banka doğrulanmış, API bilgileri kayıtlı. Canlı ortam seçimi ve geçiş onayı gerekir."
                : "Canlı için eksik: " + (!catalog.IsVerified(effective) ? "banka doğrulaması veya teyit edilmiş adresler. " : "")
                    + (!NestPay(services, effective).HasApiCredentials ? "API kullanıcı adı ve şifresi." : ""),
            HasApiUser = !string.IsNullOrEmpty(effective.ApiUser) && !string.IsNullOrEmpty(effective.ApiPassword)
        };
    }

    private async Task SetNestPayEnabledAsync(IServiceProvider services, TenantIntegrationStore store, ApplicationDbContext db,
        Tenant tenant, bool enabled, PaymentCredentialActor actor, CancellationToken ct)
    {
        NestPaySettings? current;
        try { current = store.Read<NestPaySettings>(TenantIntegrationStore.NestPaySection); }
        catch (IntegrationCredentialException) { throw new InvalidOperationException("Kayıtlı POS bilgileri okunamadı. IVA destek ile iletişime geçin."); }
        var next = current ?? store.ResolveNestPayOptions(configuration, services.GetRequiredService<ITenantContext>());
        if (!NestPay(services, next).HasKeys)
            throw new InvalidOperationException("POS bilgileriniz henüz girilmemiş. IVA destek ile iletişime geçin.");
        if (next.IsEnabled == enabled) return;
        next.IsEnabled = enabled;
        if (enabled && !NestPay(services, next).IsConfigured)
            throw new InvalidOperationException("NestPay kurulumu tamamlanmamış; platform ile iletişime geçin.");
        var environment = "nestpay-" + (next.Environment == Live ? Live : "test");
        AddNestPayAudit(db, actor, next, false, false, true);
        await store.SaveAsync(TenantIntegrationStore.NestPaySection, next, ct);
        await NotifyAsync(services, db, tenant, actor, environment, enabled, false, ct);
    }

    // Blank secrets retain the saved value only within the same account. No secret is returned by GetStatusAsync.
    public async Task SaveNestPayAsync(Guid tenantId, string? bank, string? environment, string? storeNo, string? storeKey,
        string? apiUser, string? apiPassword, bool enabled, bool confirmLive, PaymentCredentialActor actor, CancellationToken ct = default)
    {
        if (environment is not (Sandbox or Live)) throw new ArgumentException("Geçerli bir NestPay ortamı seçin.");
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await BindAsync(services, tenantId, ct);
        var db = services.GetRequiredService<ApplicationDbContext>();
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(t => t.Id == tenantId, ct);
        if (!ModuleKeys.ReadAllowed(tenant.AllowedModulesJson).Contains(ModuleKeys.OnlinePayment))
            throw new InvalidOperationException("Önce bu otelin paketinde online ödemeyi açın.");
        var store = services.GetRequiredService<TenantIntegrationStore>();
        NestPaySettings? previous = null;
        try { previous = store.Read<NestPaySettings>(TenantIntegrationStore.NestPaySection); }
        catch (IntegrationCredentialException) { }
        bank = bank?.Trim() ?? "";
        var catalog = services.GetRequiredService<NestPayBankCatalog>();
        if (catalog.Find(bank) == null) throw new ArgumentException("Yapılandırılmış listeden bir banka seçin.");
        var merchant = string.IsNullOrWhiteSpace(storeNo) ? previous?.StoreNo ?? "" : storeNo.Trim();
        var sameAccount = previous?.Bank == bank && previous.StoreNo == merchant && previous.Environment == environment;
        var next = new NestPaySettings
        {
            Bank = bank, Environment = environment, StoreNo = merchant,
            StoreKey = string.IsNullOrEmpty(storeKey) && sameAccount ? previous!.StoreKey : storeKey ?? "",
            ApiUser = string.IsNullOrWhiteSpace(apiUser) && sameAccount ? previous!.ApiUser : apiUser?.Trim() ?? "",
            ApiPassword = string.IsNullOrEmpty(apiPassword) && sameAccount ? previous!.ApiPassword : apiPassword ?? "",
            IsEnabled = enabled
        };
        if (!NestPayPaymentService.HasValidKeys(next))
            throw new ArgumentException("Mağaza no (en fazla 15 harf/rakam) ve mağaza anahtarı gereklidir. Yeni hesap veya ortam için anahtarı yeniden girin.");
        if (catalog.Gateway(next) == null)
            throw new ArgumentException("Bu bankanın ödeme adresi teyit edilip yapılandırılmalı.");
        if (string.IsNullOrEmpty(next.ApiUser) != string.IsNullOrEmpty(next.ApiPassword))
            throw new ArgumentException("API kullanıcı adı ve şifresini birlikte girin.");
        if (environment == Live && (!NestPay(services, next).HasApiCredentials || catalog.Api(next) == null))
            throw new ArgumentException("Canlı NestPay için API kullanıcısı ve teyit edilmiş API adresi gerekir.");
        if (environment == Live && !catalog.IsVerified(next))
            throw new ArgumentException("Canlı için eksik: banka doğrulaması ve teyit edilmiş canlı adresleri.");
        var selection = await db.SiteSettings.SingleOrDefaultAsync(s => s.Key == PaymentProviders.SettingKey, ct);
        if (environment == Live && (previous?.Environment != Live || selection?.Value != PaymentProviders.NestPay) && !confirmLive)
            throw new ArgumentException("Canlı ortama geçiş gerçek kart çekimi başlatır; geçişi onaylayın.");
        var keysChanged = next.StoreNo != previous?.StoreNo || next.StoreKey != previous?.StoreKey
            || next.ApiUser != previous?.ApiUser || next.ApiPassword != previous?.ApiPassword || next.Bank != previous?.Bank;
        var environmentChanged = next.Environment != previous?.Environment;
        var enabledChanged = next.IsEnabled != previous?.IsEnabled;
        var providerChanged = selection?.Value != PaymentProviders.NestPay;
        if (!keysChanged && !environmentChanged && !enabledChanged && !providerChanged) return;
        // Save never contacts the bank. Callback/reconciliation uses the archived account's ORDERSTATUS credentials.
        if (NestPayPaymentService.AccountRefFor(previous ?? new()) is { } oldRef
            && oldRef != NestPayPaymentService.AccountRefFor(next))
        {
            previous!.IsEnabled = false;
            await store.SaveAsync(TenantIntegrationStore.ArchiveSection(PaymentProviders.NestPay, oldRef), previous, ct);
        }
        AddNestPayAudit(db, actor, next, keysChanged, environmentChanged, enabledChanged);
        if (selection == null) db.SiteSettings.Add(new SiteSetting { Key = PaymentProviders.SettingKey, Value = PaymentProviders.NestPay });
        else { selection.Value = PaymentProviders.NestPay; selection.UpdatedAt = DateTime.UtcNow; }
        await store.SaveAsync(TenantIntegrationStore.NestPaySection, next, ct);
        await NotifyAsync(services, db, tenant, actor, "nestpay-" + (environment == Live ? Live : "test"), enabled, keysChanged, ct);
    }

    private static string? StoreEnding(string value) => value is { Length: >= 4 } ? value[^4..] : null;
    private static void AddNestPayAudit(ApplicationDbContext db, PaymentCredentialActor actor, NestPaySettings next,
        bool keysChanged, bool environmentChanged, bool enabledChanged) => db.PaymentCredentialAudits.Add(new()
        {
            Source = actor.Source, ActorUserId = actor.UserId, ActorEmail = actor.Email,
            Environment = "nestpay-" + (next.Environment == Live ? Live : "test"), Enabled = next.IsEnabled,
            ApiKeyEnding = StoreEnding(next.StoreNo), KeysChanged = keysChanged,
            EnvironmentChanged = environmentChanged, EnabledChanged = enabledChanged
        });
}
