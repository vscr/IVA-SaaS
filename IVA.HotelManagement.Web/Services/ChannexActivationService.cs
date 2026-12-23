using System.Security.Cryptography;
using System.Text.Json;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace IVA.HotelManagement.Web.Services;

public enum ChannexActivationState { Off, SetupPending, ConnectionError, Active }

public sealed record ChannexActivationStatus(
    ChannexActivationState State,
    bool ModuleGranted,
    bool RemoteRecordPresent,
    string? CallbackUrl,
    string? LastError,
    IReadOnlyList<string> Missing);

public enum ChannexPackageAction { None, Disabled }

public sealed record ChannexPackageResult(ChannexPackageAction Action, ChannexActivationStatus Status);

public sealed record ChannexConnectionSnapshot(bool HasApiKey, string PropertyId, ChannexEnvironment Environment,
    int HorizonDays, bool Unreadable, bool IcalSelected);

public sealed record ChannexConnectionResult(string? Message, string? Error);

public sealed record ChannexConnectionTest(string? Message, string? Error, IReadOnlyList<ChannexTestProperty> Properties);

/// <summary>
/// The single per-tenant Channex setup and activation flow. It is the ONLY path that grants/revokes the
/// Channex module, generates the platform-owned webhook secret and manages the remote webhook, so no direct
/// module edit or connection save can bypass setup.
///
/// Platform: grant the module (Grant), save and test the connection (SaveConnection, TestConnection), revoke
/// (Disable). Hotel admin: choose Channex as the channel source (Refresh) or leave it (Deactivate). Only a fully
/// verified setup reports <see cref="ChannexActivationState.Active"/>; missing info stays "SetupPending" and a
/// remote failure stays "ConnectionError" — both retryable. A stop is committed locally FIRST, then the remote
/// webhook is closed best-effort; a remote failure never rolls back the local stop and remains retryable.
/// Operations are serialized by the tenant advisory lock, and the remote service checks ownership and reads
/// back, so a double-click never produces duplicate webhooks.
/// </summary>
public sealed class ChannexActivationService(IServiceScopeFactory scopes, IConfiguration configuration)
{
    private const string CallbackPath = "/api/channex/webhook";
    private const string Section = "Channex";

    public async Task<ChannexActivationStatus> GetStatusAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        await BindAsync(scope.ServiceProvider, tenantId, ct);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var tenant = await db.Tenants.AsNoTracking().Include(t => t.Domains).SingleAsync(t => t.Id == tenantId, ct);
        return Status(tenant, ResolveOptions(scope.ServiceProvider));
    }

    // The Platform console owns the cross-tenant read. Start with active, matching properties and only
    // resolve credentials for candidate hotels to disambiguate staging and production.
    public async Task<IReadOnlyDictionary<Guid, ChannexOutage>> GetOutagesAsync(Guid[] tenantIds, CancellationToken ct)
    {
        var outages = new Dictionary<Guid, ChannexOutage>();
        if (tenantIds.Length == 0) return outages;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var connections = from connection in db.ChannelConnections.IgnoreQueryFilters().AsNoTracking()
                          join tenant in db.Tenants.AsNoTracking() on connection.TenantId equals tenant.Id
                          where tenantIds.Contains(tenant.Id) && tenant.IsActive && tenant.ChannexWebhookEnabled
                              && connection.ProviderCode == ChannexStagingMappingService.ProviderCode
                              && connection.Properties.Any(p => p.ExternalPropertyId == tenant.ChannexWebhookPropertyId)
                          select connection;
        var candidates = await ChannexCycleHealth.QueryOutages(connections, DateTime.UtcNow).ToListAsync(ct);
        foreach (var group in candidates.GroupBy(c => c.TenantId))
        {
            await using var tenantScope = scopes.CreateAsyncScope();
            await BindAsync(tenantScope.ServiceProvider, group.Key, ct);
            var options = ResolveOptions(tenantScope.ServiceProvider);
            if (!ChannexActivation.IsRuntimeActive(true, true, options) || !Enum.IsDefined(options.Environment)) continue;
            var baseUrl = ChannexStagingClient.BaseUrlFor(options.Environment);
            if (group.FirstOrDefault(c => c.ApiBaseUrl == baseUrl) is { } outage)
                outages.Add(group.Key, new ChannexOutage(outage.SinceUtc, outage.Reason));
        }
        return outages;
    }

    // Grants the right only. Nothing runs until the hotel chooses Channex as its channel source.
    public Task<ChannexActivationStatus> GrantAsync(Guid tenantId, CancellationToken ct = default) =>
        WithTenantLockAsync(tenantId, async (services, db, tenant) =>
        {
            GrantModule(tenant, true);
            await db.SaveChangesAsync(ct);
            return Status(tenant, ResolveOptions(services));
        }, ct);

    // Runs setup and turns Channex on. No-op (returns Off) when the platform has not granted the module.
    public Task<ChannexActivationStatus> RefreshAsync(Guid tenantId, CancellationToken ct = default) =>
        WithTenantLockAsync(tenantId, async (services, db, tenant) =>
            ModuleGranted(tenant)
                ? await RunSetupCoreAsync(services, db, tenant, ct)
                : Status(tenant, ResolveOptions(services)), ct);

    // The hotel leaves Channex but keeps the right and the saved connection.
    public Task<ChannexActivationStatus> DeactivateAsync(Guid tenantId, CancellationToken ct = default) =>
        WithTenantLockAsync(tenantId, async (services, db, tenant) =>
        {
            tenant.ChannexWebhookEnabled = false;
            tenant.ChannexWebhookLastError = null;
            tenant.ChannexWebhookUpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return await CloseRemoteAsync(services, db, tenant, ct);
        }, ct);

    public Task<ChannexActivationStatus> DisableAsync(Guid tenantId, CancellationToken ct = default) =>
        WithTenantLockAsync(tenantId, async (services, db, tenant) =>
        {
            StopLocally(tenant);
            await db.SaveChangesAsync(ct);
            return await CloseRemoteAsync(services, db, tenant, ct);
        }, ct);

    /// <summary>
    /// The platform operator states that the remote webhook was deleted by hand in the Channex panel (e.g. the
    /// hotel's API key no longer works, so <see cref="DisableAsync"/> can never close it). Only the local record of
    /// the remote webhook is forgotten; no Channex call is made. Refused while the channel is on (module granted or
    /// webhook enabled), since the remote record is then still in use. Leaves an operator trail in the log.
    /// </summary>
    public Task<ChannexActivationStatus> ForgetRemoteWebhookAsync(Guid tenantId, bool confirmed, string? actorUserId,
        CancellationToken ct = default) =>
        WithTenantLockAsync(tenantId, async (services, db, tenant) =>
        {
            if (ModuleGranted(tenant) || tenant.ChannexWebhookEnabled)
                throw new InvalidOperationException("Channex açıkken uzak kayıt elle silinmiş sayılamaz. Önce Channex yetkisini kaldırın.");
            if (string.IsNullOrWhiteSpace(tenant.ChannexWebhookExternalId))
                throw new InvalidOperationException("Bu otelin kayıtlı bir uzak Channex webhook'u yok.");
            if (!confirmed)
                throw new InvalidOperationException("Webhook'un Channex panelinde silindiğini doğruladığınızı onaylayın.");
            var forgotten = tenant.ChannexWebhookExternalId;
            tenant.ChannexWebhookExternalId = null;
            tenant.ChannexWebhookPropertyId = null;
            tenant.ChannexWebhookCallbackUrl = null;
            tenant.ChannexWebhookLastError = null;
            tenant.ChannexWebhookUpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            (services.GetService<ILoggerFactory>()?.CreateLogger<ChannexActivationService>() ?? NullLogger<ChannexActivationService>.Instance)
                .LogWarning("Channex remote webhook marked as deleted by hand: {TenantId}, {WebhookId}, by {ActorUserId}; no Channex call made",
                    tenant.Id, forgotten, actorUserId ?? "");
            return Status(tenant, ResolveOptions(services));
        }, ct);

    public async Task<ChannexConnectionSnapshot> GetConnectionAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        await BindAsync(scope.ServiceProvider, tenantId, ct);
        var unreadable = false;
        try { scope.ServiceProvider.GetRequiredService<TenantIntegrationStore>().Read<ChannexOptions>(Section); }
        catch (IntegrationCredentialException) { unreadable = true; }
        var options = ResolveOptions(scope.ServiceProvider);
        var ical = await scope.ServiceProvider.GetRequiredService<ISiteSettingService>().GetValueAsync(ChannelSourceGuard.IcalSettingKey);
        return new(!string.IsNullOrWhiteSpace(options.ApiKey), options.PropertyId ?? "", options.Environment,
            options.HorizonDays is > 0 and var days ? days : 90, unreadable, ical == "true");
    }

    // Reads the account's properties with the entered (or saved) key. Saves nothing.
    public async Task<ChannexConnectionTest> TestConnectionAsync(Guid tenantId, ChannexConnectViewModel model, CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        await BindAsync(scope.ServiceProvider, tenantId, ct);
        try
        {
            var current = ResolveOptions(scope.ServiceProvider);
            var environmentError = EnvironmentChangeError(current, model, requireConfirmation: false, out _);
            if (environmentError != null) return new(null, environmentError, []);
            var apiKey = string.IsNullOrWhiteSpace(model.ApiKey) ? current.ApiKey : model.ApiKey.Trim();
            if (string.IsNullOrWhiteSpace(apiKey)) return new(null, "API anahtarını girin.", []);
            var properties = await scope.ServiceProvider.GetRequiredService<ChannexStagingClient>()
                .GetPropertiesAsync(model.Environment, apiKey, ct);
            if (!Guid.TryParse(model.PropertyId, out var wanted))
                return new($"Bağlantı başarılı: bu API anahtarıyla {properties.Count} otel bulundu. Otel kimliğini seçip kaydedin.", null, properties);
            return properties.Any(p => Guid.TryParse(p.Id, out var id) && id == wanted)
                ? new("Bağlantı başarılı: API anahtarı geçerli ve Property ID hesapta bulundu.", null, properties)
                : new("API anahtarı geçerli, ancak bu Property ID hesapta bulunamadı. Property ID'yi kontrol edin.", null, properties);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(null, ex is ChannexStagingException or IntegrationCredentialException ? ex.Message
                : "Bağlantı testi başarısız. API anahtarı ve Property ID'yi kontrol edin.", []);
        }
    }

    // One lock owner and one transaction: the environment decision, the reset of the old environment's webhook binding
    // and queued jobs, and the new connection info commit together or roll back together. A connection that is in use
    // is verified again right after the commit; otherwise it waits until the hotel chooses Channex.
    public async Task<ChannexConnectionResult> SaveConnectionAsync(Guid tenantId, ChannexConnectViewModel model, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(model.PropertyId)) return new(null, "Property ID zorunludur.");
        string message;
        bool inUse;
        try
        {
            (message, inUse) = await WithTenantLockAsync(tenantId, async (services, db, tenant) =>
            {
                await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
                var store = services.GetRequiredService<TenantIntegrationStore>();
                var previous = store.Read<ChannexOptions>(Section) ?? ResolveOptions(services);
                var error = EnvironmentChangeError(previous, model, requireConfirmation: true, out var environmentChanged);
                if (error != null) throw new ChannexStagingException(error);
                var options = new ChannexOptions
                {
                    Enabled = true,
                    WebhookSecret = string.IsNullOrWhiteSpace(previous.WebhookSecret) ? GenerateSecret() : previous.WebhookSecret,
                    ApiKey = string.IsNullOrWhiteSpace(model.ApiKey) ? previous.ApiKey ?? "" : model.ApiKey.Trim(),
                    PropertyId = (model.PropertyId ?? "").Trim(),
                    Environment = model.Environment,
                    TimeZoneId = string.IsNullOrWhiteSpace(tenant.TimeZoneId) ? "Europe/Istanbul" : tenant.TimeZoneId,
                    HorizonDays = model.HorizonDays
                };
                options.Validate();
                var changed = previous.Environment != options.Environment
                    || !Guid.TryParse(previous.PropertyId, out var previousProperty)
                    || previousProperty != Guid.Parse(options.PropertyId)
                    || !string.Equals(previous.ApiKey, options.ApiKey, StringComparison.Ordinal);
                var wasActive = tenant.ChannexWebhookEnabled;
                if (environmentChanged)
                    await ResetForEnvironmentChangeAsync(db, ct);
                else if (changed)
                {
                    // The new key/property is not activated just because the old connection was. Commit this
                    // stop together with the new settings so even a NEW scope cannot process anything until verified.
                    tenant.ChannexWebhookEnabled = false;
                    tenant.ChannexWebhookLastError = null;
                    tenant.ChannexWebhookUpdatedAt = DateTime.UtcNow;
                }
                if (previous.HorizonDays != options.HorizonDays || previous.TimeZoneId != options.TimeZoneId)
                {
                    // Configuration changes also invalidate the calendar; an idle event-driven worker
                    // must not wait until tomorrow to send the newly configured horizon/timezone.
                    var baseUrl = ChannexStagingClient.BaseUrlFor(options.Environment);
                    var calendarPropertyId = Guid.Parse(options.PropertyId).ToString("D");
                    var states = await db.ChannexSyncStates.Where(s => s.ChannelConnection.ApiBaseUrl == baseUrl
                        && s.ChannelConnection.ProviderCode == ChannexStagingMappingService.ProviderCode
                        && s.ChannelConnection.Properties.Any(p => p.ExternalPropertyId == calendarPropertyId)).ToListAsync(ct);
                    foreach (var state in states) state.LastFullPushAt = null;
                }
                await store.SaveChannexPlatformSettingsAsync(options, ct);
                if (environmentChanged) await store.RotateChannexWebhookSecretAsync(ct);
                await db.SaveChangesAsync(ct);
                if (transaction != null) await transaction.CommitAsync(ct);
                return (environmentChanged
                    ? $"Channex ortamı {options.Environment} olarak değiştirildi ve bağlantı bilgileri kaydedildi. Önceki ortamın webhook bağlantısı ve bekleyen gönderimleri bırakıldı; otel panelinde İçerik senkronizasyonu → Fiyat/stok kuyruğa al → Geri okuyarak doğrula adımları bu ortamda yeniden çalıştırılmalı."
                    : "Channex bağlantı bilgileri kaydedildi (şifreli).", wasActive);
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(null, ex is ChannexStagingException or IntegrationCredentialException or ArgumentException or FormatException or TimeZoneNotFoundException
                ? ex.Message : "İşlem tamamlanamadı.");
        }
        if (!inUse) return new(message, null);
        try
        {
            var status = await RefreshAsync(tenantId, ct);
            return status.State switch
            {
                ChannexActivationState.Active => new("Bağlantı bilgileri kaydedildi ve Channex kurulumu doğrulandı (aktif).", null),
                ChannexActivationState.ConnectionError => new(null, status.LastError ?? "Bağlantı bilgileri kaydedildi; Channex kurulumu doğrulanamadı. Yeniden deneyin."),
                _ => new(message, null)
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(null, ex is ChannexStagingException ? ex.Message : "Bağlantı bilgileri kaydedildi; kurulum kontrolü şu an yapılamadı.");
        }
    }

    // A saved key belongs to one Channex environment: switching must be explicit and bring that environment's key.
    private static string? EnvironmentChangeError(ChannexOptions current, ChannexConnectViewModel model, bool requireConfirmation, out bool changed)
    {
        changed = false;
        if (!Enum.IsDefined(model.Environment)) return "Channex ortamı yalnız Staging veya Production olabilir.";
        var hasExisting = !string.IsNullOrWhiteSpace(current.ApiKey) || Guid.TryParse(current.PropertyId, out _);
        changed = hasExisting && current.Environment != model.Environment;
        if (!changed) return null;
        if (string.IsNullOrWhiteSpace(model.ApiKey))
            return "Ortam değiştirirken yeni ortamın API anahtarını girin; kayıtlı anahtar başka ortama gönderilmez.";
        if (requireConfirmation && !model.ConfirmEnvironmentChange)
            return "Ortam değişikliğini onaylayın: mevcut Channex kurulumu durdurulur ve yeni ortamda yeniden yapılır.";
        return null;
    }

    /// <summary>
    /// Saves the platform package form and its Channex selection under ONE hold of the tenant lock, deciding from
    /// the state read inside it. The lock is a non-blocking session lock owned by one connection, so Grant/Disable
    /// must not be called from here or wrapped by an outer lock: their own acquire would always report a conflict.
    /// A concurrent operation gets the "another Channex operation" conflict instead of a stale decision. The package
    /// and a Channex stop commit together; remote work follows, with the same failure/retry rules as Disable. Selecting
    /// Channex only grants the right; it never turns Channex on over the hotel's channel source choice.
    /// </summary>
    public Task<ChannexPackageResult> ApplyPackageAsync(Guid tenantId, string? packageName, IEnumerable<string>? modules,
        CancellationToken ct = default)
    {
        var package = TenantPackages.Normalize(packageName);
        var selected = TenantPackages.NormalizeSelection(package, modules);
        var wanted = selected.Contains(ModuleKeys.ChannelChannex);
        return WithTenantLockAsync(tenantId, async (services, db, tenant) =>
        {
            if (!wanted && (ModuleGranted(tenant) || tenant.ChannexWebhookEnabled))
            {
                StopLocally(tenant);
                TenantCatalogService.ApplyPackage(tenant, package, selected);
                await db.SaveChangesAsync(ct);
                return new ChannexPackageResult(ChannexPackageAction.Disabled, await CloseRemoteAsync(services, db, tenant, ct));
            }
            TenantCatalogService.ApplyPackage(tenant, package, selected);
            if (wanted) GrantModule(tenant, true);
            await db.SaveChangesAsync(ct);
            return new ChannexPackageResult(ChannexPackageAction.None, Status(tenant, ResolveOptions(services)));
        }, ct);
    }

    /// <summary>
    /// Explicit re-setup when the hotel moves its Channex connection to another environment (Staging/Production).
    /// Stops the runtime locally, forgets the old environment's webhook binding and closes every queued Channex job
    /// without sending it, so no key, webhook id or queued ARI of one environment reaches the other. Remote ids stay on
    /// the old environment's connection record (lookups are environment-scoped) and are never reused. The old
    /// environment's webhook is left there untouched; Connect rotates the local secret in the same transaction, so
    /// its calls fail authentication even when the two environments use the same property UUID. The next Refresh/Enable
    /// verifies and activates the new environment.
    ///
    /// Runs on the caller's <paramref name="db"/>, inside the caller's transaction, while the caller holds this tenant's
    /// Channex lock on that same connection (SaveConnectionAsync): the reset and the new connection info commit
    /// together or not at all. It takes no lock of its own; a second lock from another connection would wait on the
    /// caller's lock forever.
    /// </summary>
    private static async Task ResetForEnvironmentChangeAsync(ApplicationDbContext db, CancellationToken ct = default)
    {
        if (db.Database.IsRelational() && db.Database.CurrentTransaction == null)
            throw new InvalidOperationException("Ortam değişimi yalnız Channex kilidi ve açık bir transaction içinde uygulanır.");
        var tenantId = db.CurrentTenantId;
        if (tenantId == Guid.Empty)
            throw new InvalidOperationException("Tenant bağlamı olmadan Channex ortamı değiştirilemez.");
        var tenant = await db.Tenants.SingleAsync(t => t.Id == tenantId, ct);
        tenant.ChannexWebhookEnabled = false;
        tenant.ChannexWebhookExternalId = null;
        tenant.ChannexWebhookPropertyId = null;
        tenant.ChannexWebhookCallbackUrl = null;
        tenant.ChannexWebhookLastError = null;
        tenant.ChannexWebhookUpdatedAt = DateTime.UtcNow;
        var channexConnections = db.ChannelConnections
            .Where(c => c.ProviderCode == ChannexStagingMappingService.ProviderCode).Select(c => c.Id);
        foreach (var job in await db.ChannelSyncOutbox
                     .Where(j => j.Status != ChannelSyncStatus.Completed && channexConnections.Contains(j.ChannelConnectionId))
                     .ToListAsync(ct))
        {
            job.Status = ChannelSyncStatus.Completed;
            job.CompletedAt = DateTime.UtcNow;
            job.LastError = "Channex ortamı değişti; iş gönderilmeden kapatıldı.";
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task<ChannexActivationStatus> RunSetupCoreAsync(IServiceProvider services,
        ApplicationDbContext db, Tenant tenant, CancellationToken ct)
    {
        var store = services.GetRequiredService<TenantIntegrationStore>();
        var options = ResolveOptions(services);
        var missing = Missing(tenant, options, includeSecret: false);
        if (missing.Count > 0)
        {
            // Not an error: keep the control on and wait for the missing prerequisites. Setup did not run,
            // so nothing is marked active and no remote call is made.
            tenant.ChannexWebhookEnabled = false;
            tenant.ChannexWebhookLastError = null;
            tenant.ChannexWebhookUpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return Status(tenant, options);
        }

        if (string.IsNullOrWhiteSpace(options.WebhookSecret))
        {
            options.WebhookSecret = GenerateSecret();
            await store.SaveChannexPlatformSettingsAsync(options, ct);
        }
        options.Validate();
        var callback = Callback(tenant);

        try
        {
            var properties = await services.GetRequiredService<ChannexStagingClient>().GetPropertiesAsync(options.Environment, options.ApiKey, ct);
            var propertyId = Guid.Parse(options.PropertyId).ToString("D");
            if (!properties.Any(p => string.Equals(p.Id, propertyId, StringComparison.OrdinalIgnoreCase)))
                throw new ChannexStagingException("Property ID bu Channex API anahtarında bulunamadı.");

            var externalId = await services.GetRequiredService<ChannexWebhookRemoteService>()
                .UpsertAsync(options.ApiKey, tenant.Id, propertyId, callback, options.WebhookSecret,
                    tenant.ChannexWebhookExternalId, ct, options.Environment);
            tenant.ChannexWebhookExternalId = externalId;
            tenant.ChannexWebhookPropertyId = propertyId;
            tenant.ChannexWebhookCallbackUrl = callback;
            tenant.ChannexWebhookEnabled = true;
            tenant.ChannexWebhookLastError = null;
            tenant.ChannexWebhookUpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            tenant.ChannexWebhookEnabled = false;
            tenant.ChannexWebhookLastError = SafeError(ex, "Uzak Channex webhook kaydı oluşturulamadı. Yeniden deneyin.");
            tenant.ChannexWebhookUpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
        }
        return Status(tenant, options);
    }

    // Local switch is authoritative: revoke the module and stop inbound processing FIRST; the caller commits. The
    // worker, manual sync and the webhook endpoint all gate on these, so sync halts even if the remote close fails.
    private static void StopLocally(Tenant tenant)
    {
        GrantModule(tenant, false);
        tenant.ChannexWebhookEnabled = false;
        tenant.ChannexWebhookLastError = null;
        tenant.ChannexWebhookUpdatedAt = DateTime.UtcNow;
    }

    private async Task<ChannexActivationStatus> CloseRemoteAsync(IServiceProvider services, ApplicationDbContext db,
        Tenant tenant, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(tenant.ChannexWebhookExternalId))
        {
            try
            {
                var options = ResolveOptions(services);
                var callback = tenant.ChannexWebhookCallbackUrl ?? Callback(tenant);
                var propertyId = tenant.ChannexWebhookPropertyId ?? options.PropertyId;
                var remainingId = await services.GetRequiredService<ChannexWebhookRemoteService>()
                    .DisableAsync(options.ApiKey, tenant.Id, propertyId, callback, options.WebhookSecret,
                        tenant.ChannexWebhookExternalId, ct, options.Environment);
                tenant.ChannexWebhookExternalId = remainingId;
                await db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                tenant.ChannexWebhookLastError = SafeError(ex,
                    "Channex yerelde kapatıldı; uzak webhook kaydı kapatılamadı. Yeniden deneyin.");
                await db.SaveChangesAsync(CancellationToken.None);
            }
        }
        return Status(tenant, ResolveOptions(services));
    }

    private async Task<T> WithTenantLockAsync<T>(Guid tenantId,
        Func<IServiceProvider, ApplicationDbContext, Tenant, Task<T>> action, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await BindAsync(scope.ServiceProvider, tenantId, ct);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var gate = db.Database.IsRelational() ? new ChannexDatabaseLock(db) : null;
        if (gate != null) await gate.AcquireAsync(ct);
        var tenant = await db.Tenants.Include(t => t.Domains).SingleAsync(t => t.Id == tenantId, ct);
        return await action(scope.ServiceProvider, db, tenant);
    }

    private ChannexOptions ResolveOptions(IServiceProvider services) =>
        services.GetRequiredService<TenantIntegrationStore>()
            .ResolveChannexOptions(configuration, services.GetRequiredService<ITenantContext>());

    private ChannexActivationStatus Status(Tenant tenant, ChannexOptions options)
    {
        var granted = ModuleGranted(tenant);
        var missing = Missing(tenant, options, includeSecret: true);
        var callback = tenant.Domains.Any(d => d.VerifiedAt != null) ? Callback(tenant) : null;
        var remotePresent = !string.IsNullOrWhiteSpace(tenant.ChannexWebhookExternalId);
        var state = !granted ? ChannexActivationState.Off
            : tenant.ChannexWebhookEnabled ? ChannexActivationState.Active
            : !string.IsNullOrWhiteSpace(tenant.ChannexWebhookLastError) ? ChannexActivationState.ConnectionError
            : ChannexActivationState.SetupPending;
        return new(state, granted, remotePresent, callback, tenant.ChannexWebhookLastError, missing);
    }

    private static List<string> Missing(Tenant tenant, ChannexOptions options, bool includeSecret)
    {
        var missing = new List<string>();
        if (!tenant.IsActive) missing.Add("Otel aktif olmalıdır.");
        if (!tenant.Domains.Any(d => d.VerifiedAt != null)) missing.Add("Doğrulanmış tenant domaini gerekir.");
        if (!ModuleGranted(tenant)) missing.Add("Channex modül hakkı verilmelidir.");
        if (string.IsNullOrWhiteSpace(options.ApiKey) || !Guid.TryParse(options.PropertyId, out _))
            missing.Add("Tenant Channex bağlantı bilgileri (API anahtarı ve Property ID) girilmelidir.");
        if (includeSecret && string.IsNullOrWhiteSpace(options.WebhookSecret))
            missing.Add("Webhook secret henüz platform tarafından üretilmedi.");
        return missing;
    }

    private static bool ModuleGranted(Tenant tenant) =>
        ModuleKeys.ReadAllowed(tenant.AllowedModulesJson).Contains(ModuleKeys.ChannelChannex);

    private static void GrantModule(Tenant tenant, bool grant)
    {
        var allowed = ModuleKeys.ReadAllowed(tenant.AllowedModulesJson);
        var changed = grant ? allowed.Add(ModuleKeys.ChannelChannex) : allowed.Remove(ModuleKeys.ChannelChannex);
        if (changed)
            tenant.AllowedModulesJson = JsonSerializer.Serialize(allowed.Select(m => m.ToLowerInvariant()).Order());
    }

    private static string Callback(Tenant tenant)
    {
        var domain = tenant.Domains.SingleOrDefault(d => d.VerifiedAt != null)
            ?? throw new InvalidOperationException("Doğrulanmış tenant domaini gerekir.");
        return $"https://{domain.Host}{CallbackPath}";
    }

    private static async Task BindAsync(IServiceProvider services, Guid tenantId, CancellationToken ct)
    {
        var tenant = services.GetRequiredService<ITenantContext>();
        if (!tenant.IsResolved)
            await services.GetRequiredService<TenantAccessService>().InitializePlatformAsync(tenantId, ct);
        else if (tenant.Tenant.Id != tenantId)
            throw new InvalidOperationException("Platform Channex işlemi farklı tenant bağlamında çalıştırılamaz.");
    }

    private static string GenerateSecret()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string SafeError(Exception ex, string fallback)
    {
        var message = ex is ChannexStagingException or InvalidOperationException ? ex.Message : fallback;
        return message.Length <= 1000 ? message : message[..1000];
    }
}
