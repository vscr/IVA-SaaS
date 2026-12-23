using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Web.Services;

// The existing controller's local read projection, shared by the owner and platform support.
// No remote calls, synchronization decisions or mutation logic live here.
public sealed class ChannexScreenReader(ApplicationDbContext db, ChannexSyncService sync, TenantIntegrationStore store,
    ChannexReadbackDetailsCache readbackDetails, ChannelSupportService? ownerScreen = null)
{
    private const string Section = "Channex";
    private string ChannexBaseUrl => ChannexStagingClient.BaseUrlFor(sync.Options.Environment);
    public async Task<ChannexOperationsViewModel> ReadAsync(IDictionary<string, object?> notices, string? actor, CancellationToken ct, bool overviewOnly = false)
    {
        string? Notice(string key) => notices.TryGetValue(key, out var value) ? value as string : null;
        ChannexOptions? saved = null;
        string? credentialError = null;
        try { saved = store.Read<ChannexOptions>(Section); }
        catch (IntegrationCredentialException ex) { credentialError = ex.Message; }
        var model = new ChannexOperationsViewModel
        {
            PropertyId = sync.Options.PropertyId,
            Environment = sync.Options.Environment,
            Configured = !string.IsNullOrWhiteSpace(sync.Options.ApiKey) && Guid.TryParse(sync.Options.PropertyId, out _),
            TimeZoneId = string.IsNullOrWhiteSpace(sync.Options.TimeZoneId) ? "Europe/Istanbul" : sync.Options.TimeZoneId,
            HorizonDays = sync.Options.HorizonDays is > 0 and var h ? h : 90,
            HasSavedApiKey = !string.IsNullOrWhiteSpace(saved?.ApiKey) || !string.IsNullOrWhiteSpace(sync.Options.ApiKey),
            SavedInDatabase = store.Has(Section),
            Message = Notice("ChannexMessage"),
            Warning = Notice("ChannexWarning"),
            Error = credentialError ?? Notice("ChannexError")
        };
        var tenantWebhook = await db.Tenants.AsNoTracking().Where(t => t.Id == db.CurrentTenantId)
            .Select(t => new { t.ChannexWebhookEnabled, t.ChannexWebhookPropertyId, t.ChannexWebhookLastError, t.TimeZoneId })
            .SingleOrDefaultAsync(ct);
        model.HotelTimeZone = TenantTimeZone.Resolve(tenantWebhook?.TimeZoneId);
        model.PlatformActive = tenantWebhook?.ChannexWebhookEnabled == true
            && string.Equals(tenantWebhook.ChannexWebhookPropertyId, sync.Options.PropertyId, StringComparison.OrdinalIgnoreCase);
        model.PlatformStatusText = model.PlatformActive ? "Aktif"
            : !string.IsNullOrWhiteSpace(tenantWebhook?.ChannexWebhookLastError) ? "Bağlantı hatası"
            : "Kanal kaynağı seçilmedi";
        // Ham bağlantı hatası (HTTP kodu, anahtar talimatı) otel panelinde gösterilmez; platform otel detayında görür.
        model.PlatformStatusDetail = ChannelProblemNotice.ForOwner(tenantWebhook?.ChannexWebhookLastError);
        try
        {
            var baseUrl = ChannexBaseUrl;
            var propertyId = Guid.TryParse(sync.Options.PropertyId, out var configuredProperty) ? configuredProperty.ToString("D") : sync.Options.PropertyId;
            var connections = db.ChannelConnections.AsNoTracking().Where(c => c.ProviderCode == ChannexStagingMappingService.ProviderCode
                && c.ApiBaseUrl == baseUrl && c.Properties.Any(p => p.ExternalPropertyId == propertyId));
            var id = await connections.Select(c => (int?)c.Id).SingleOrDefaultAsync(ct);
            if (id != null)
            {
                if (model.PlatformActive && await ChannexCycleHealth.QueryOutages(connections, DateTime.UtcNow).SingleOrDefaultAsync(ct) is { } outage)
                    model.Outage = new ChannexOutage(outage.SinceUtc, ChannelProblemNotice.Owner); // teknik neden: platform + günlük
                model.State = await db.ChannexSyncStates.AsNoTracking().SingleOrDefaultAsync(s => s.ChannelConnectionId == id, ct);
                model.FailedJobCount = await db.ChannelSyncOutbox.CountAsync(j => j.ChannelConnectionId == id && j.Status == ChannelSyncStatus.Failed, ct);
                if (!overviewOnly)
                {
                    model.ReadbackDetails = readbackDetails.Get(actor, sync.Options.Environment,
                        sync.Options.PropertyId, model.State?.LastReadbackAt);
                    model.Jobs = await db.ChannelSyncOutbox.AsNoTracking().Where(j => j.ChannelConnectionId == id).OrderByDescending(j => j.Id).Take(30).ToListAsync(ct);
                    model.Revisions = await db.ChannelBookingRevisions.AsNoTracking().Where(r => r.ChannelConnectionId == id).OrderByDescending(r => r.Id).Take(50).ToListAsync(ct);
                    model.Issues = await db.ChannelSyncIssues.AsNoTracking().Where(i => i.ChannelConnectionId == id && !i.IsResolved
                        && i.IssueType != ChannexCycleHealth.OutageIssueType).OrderByDescending(i => i.Id).Take(50).ToListAsync(ct);
                    model.PendingJobCount = await db.ChannelSyncOutbox.CountAsync(j => j.ChannelConnectionId == id
                        && (j.Status == ChannelSyncStatus.Pending || j.Status == ChannelSyncStatus.Processing), ct);

                    // Kurulum adımlarının "tamamlandı" durumu: yalnız ekran ipucu, işlemleri sunucudaki aktivasyon denetimi açar.
                    var types = await db.ChannelRoomTypes.AsNoTracking()
                        .Where(t => t.IsActive && t.ChannelPropertyMapping.ChannelConnectionId == id
                            && t.ChannelPropertyMapping.ExternalPropertyId == sync.Options.PropertyId)
                        .Select(t => new
                        {
                            Synced = t.ExternalRoomTypeId != null && t.ExternalRatePlanId != null,
                            Rooms = t.Members.Count(m => m.IsActive && m.Room.IsActive)
                        })
                        .ToListAsync(ct);
                    model.RoomTypeCount = types.Count(t => t.Rooms > 0);
                    model.SyncedRoomTypeCount = types.Count(t => t.Synced && t.Rooms > 0);
                    model.SyncedRoomCount = types.Where(t => t.Synced).Sum(t => t.Rooms);
                    model.PropertyName = await db.ChannelPropertyMappings.AsNoTracking()
                        .Where(p => p.ChannelConnectionId == id && p.ExternalPropertyId == sync.Options.PropertyId)
                        .Select(p => p.PropertyName).FirstOrDefaultAsync(ct);

                    // Uyarı satırlarından PMS rezervasyonuna bağlantı: uyarının referansı Channex rezervasyon ya da revizyon kimliğidir.
                    var references = model.Issues.Select(i => i.ExternalReference!).Where(r => !string.IsNullOrEmpty(r)).Distinct().ToList();
                    if (references.Count > 0)
                        foreach (var link in await db.ChannelBookingRevisions.AsNoTracking()
                                     .Where(r => r.ChannelConnectionId == id && r.ReservationId != null
                                         && (references.Contains(r.ExternalBookingId) || references.Contains(r.ExternalRevisionId)))
                                     .OrderByDescending(r => r.Id)
                                     .Select(r => new { r.ExternalBookingId, r.ExternalRevisionId, r.ReservationId })
                                     .ToListAsync(ct))
                        {
                            model.ReservationByReference.TryAdd(link.ExternalBookingId, link.ReservationId!.Value);
                            model.ReservationByReference.TryAdd(link.ExternalRevisionId, link.ReservationId!.Value);
                        }
                }
            }
            if (!overviewOnly) model.ActiveRoomCount = await db.Rooms.CountAsync(r => r.IsActive, ct);
        }
        catch (System.Data.Common.DbException) { model.Error = "Channex çalışma tabloları okunamadı. Yeni migration'ı uygulayın ve veritabanı bağlantısını kontrol edin."; }
        if (ownerScreen != null) await ownerScreen.EnrichAsync(model, ct, overviewOnly);
        return model;
    }
}
