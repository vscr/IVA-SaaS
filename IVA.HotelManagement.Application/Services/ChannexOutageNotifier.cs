using System.Net;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Application.Services;

/// <summary>
/// Channex kesinti e-postası (bildirim kuyruğu teslimatı). Kuyruk worker'ı her oteli kendi kapsamında çalıştırır:
/// veritabanı, SMTP ayarları, yönetici adresleri ve site ayarları hep o otelindir; platform sahibine bir şey gitmez.
/// İçerik sade Türkçedir; API anahtarı, ham Channex/HTTP hatası veya teknik ayrıntı yazılmaz.
/// </summary>
public sealed class ChannexOutageNotifier(
    ApplicationDbContext db,
    IEmailService emailService,
    IMailConfigurationService mailConfiguration,
    ISiteSettingService siteSettings,
    IModuleService modules,
    ITenantContext tenant,
    ILogger<ChannexOutageNotifier> logger,
    ITenantSiteAddress? siteAddress = null) : IChannexOutageNotifier
{
    private const string ContactPlatform = "Sorun sürerse platform yöneticisiyle (IVA) iletişime geçin.";

    public async Task<bool> NotifyAdminsAsync(int noticeId, ChannexOutageMailStage stage, ChannexOutageCause cause, DateTime sinceUtc)
    {
        var notice = await db.ChannelSyncIssues.AsNoTracking().Include(i => i.ChannelConnection).ThenInclude(c => c.Properties)
            .SingleOrDefaultAsync(i => i.Id == noticeId && i.IssueType == ChannexCycleHealth.OutageIssueType);
        // The notice is deleted with its connection. An outage that ended before its email left stays silent,
        // and "back online" is only sent when an outage email really reached the admins.
        if (notice == null)
            return Skip("notice_missing");
        if (stage == ChannexOutageMailStage.Recovered
                ? !notice.IsResolved || !await ChannexOutageMail.OutageMailSentAsync(db, noticeId)
                : notice.IsResolved)
            return Skip("stage_not_applicable");
        if (!await ChannexActiveForAsync(notice.ChannelConnection))
            return Skip("channex_inactive");
        if (!await emailService.IsEnabledAsync())
            return Skip("smtp_unavailable");
        var recipients = (await mailConfiguration.GetSettingsAsync()).GetAdminEmails()
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (recipients.Count == 0)
            return Skip("no_admin_email");

        var settings = await siteSettings.GetAllAsync();
        var hotel = SiteBranding.Name(settings, tenant.IsResolved ? tenant.Tenant.Name : null);
        var siteBase = siteAddress == null ? null : await siteAddress.GetBaseUrlAsync();
        var (subject, html) = Build(stage, cause, hotel, sinceUtc, notice.ResolvedAt ?? DateTime.UtcNow, settings, siteBase);

        var sent = 0;
        foreach (var to in recipients)
        {
            // EmailService logs only the failure kind; its error text is not logged again here.
            var (success, _) = await emailService.SendEmailAsync(to, to, subject, html);
            if (success) sent++;
        }
        if (sent == 0)
            throw new InvalidOperationException("Channex outage notification delivery failed.");
        if (sent < recipients.Count)
            logger.LogWarning("Channex kesinti e-postası bazı yöneticilere gönderilemedi ({Failed}/{Total}).",
                recipients.Count - sent, recipients.Count);
        return true;
    }

    private bool Skip(string reason)
    {
        logger.LogDebug("Channex kesinti e-postası gönderilmedi: {Reason}", reason);
        return false;
    }

    // Same switches the Channex worker and runtime guard use: hotel module on, platform grant and activation on,
    // and the notice's connection is still the one bound to the activated property (not removed or replaced).
    private async Task<bool> ChannexActiveForAsync(ChannelConnection connection)
    {
        if (!tenant.IsResolved || !await modules.IsEnabledAsync(ModuleKeys.ChannelChannex)) return false;
        var tenantId = tenant.Tenant.Id;
        var activation = await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId)
            .Select(t => new { t.IsActive, t.AllowedModulesJson, t.ChannexWebhookEnabled, t.ChannexWebhookPropertyId })
            .SingleOrDefaultAsync();
        if (activation is not { IsActive: true, ChannexWebhookEnabled: true }
            || !ModuleKeys.ReadAllowed(activation.AllowedModulesJson).Contains(ModuleKeys.ChannelChannex)
            || !Guid.TryParse(activation.ChannexWebhookPropertyId, out var property))
            return false;
        return connection.TenantId == tenantId && connection.ProviderCode == ChannexStagingMappingService.ProviderCode
            && connection.Properties.Any(p => Guid.TryParse(p.ExternalPropertyId, out var mapped) && mapped == property);
    }

    internal static (string Subject, string Html) Build(ChannexOutageMailStage stage, ChannexOutageCause cause, string hotel,
        DateTime sinceUtc, DateTime recoveredUtc, IReadOnlyDictionary<string, string?> settings, string? siteBase = null)
    {
        static string E(string? v) => WebUtility.HtmlEncode(v ?? string.Empty);
        var turkey = TenantTimeZone.Resolve(TenantTimeZone.Default);
        string Time(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), turkey)
            .ToString("dd.MM.yyyy HH:mm") + " (Türkiye saati)";

        var (title, icon, color) = stage switch
        {
            ChannexOutageMailStage.Down => ("Channex bağlantısı kesildi", "⚠️", "#c0392b"),
            ChannexOutageMailStage.StillDown => ("Channex bağlantısı hâlâ kesik", "⚠️", "#c0392b"),
            _ => ("Channex bağlantısı yeniden çalışıyor", "✅", "#1e7e34")
        };
        var subject = string.IsNullOrWhiteSpace(hotel) ? title : $"{title} – {hotel}";
        var lead = stage switch
        {
            ChannexOutageMailStage.Down => "Otelinizin Channex kanal yöneticisi bağlantısı çalışmıyor.",
            ChannexOutageMailStage.StillDown => "Otelinizin Channex kanal yöneticisi bağlantısı hâlâ çalışmıyor.",
            _ => "Otelinizin Channex kanal yöneticisi bağlantısı yeniden çalışıyor."
        };

        var rows = (string.IsNullOrWhiteSpace(hotel) ? "" : ReservationNotificationService.DetailRow("Otel", E(hotel), "left"))
            + ReservationNotificationService.DetailRow("Kesinti başlangıcı", E(Time(sinceUtc)), "left");
        string body;
        if (stage == ChannexOutageMailStage.Recovered)
        {
            rows += ReservationNotificationService.DetailRow("Düzelme zamanı", E(Time(recoveredUtc)), "left", true, color);
            body = Paragraph("Bekleyen fiyat ve müsaitlik güncellemeleri otomatik olarak gönderilir. Kesinti süresince "
                + "kanallardan gelen rezervasyonları panelde kontrol etmenizi öneririz.");
        }
        else
        {
            rows += ReservationNotificationService.DetailRow("Neden", E(CauseText(cause)), "left", true, color);
            var action = cause == ChannexOutageCause.ApiKey
                ? "Channex API anahtarı geçersiz. Yeni anahtarın girilmesi için platform yöneticisiyle (IVA) iletişime geçin."
                : "Sistem bağlantıyı her dakika kendiliğinden yeniden deniyor. Bu arada yeni rezervasyonları kanalların kendi "
                  + "panellerinden kontrol edin. " + ContactPlatform;
            body = Paragraph("<strong>Bu ne demek?</strong> Bu sürede kanallardan (Booking.com, Expedia vb.) gelen yeni "
                       + "rezervasyonlar panele düşmeyebilir; fiyat ve müsaitlik değişiklikleriniz kanallara gitmeyebilir.", encode: false)
                   + Paragraph("<strong>Ne yapmalısınız?</strong> " + E(action), encode: false)
                   + Paragraph(stage == ChannexOutageMailStage.Down
                       ? "Bağlantı düzelince ayrıca bilgilendirileceksiniz. Kesinti sürerse günde en fazla bir hatırlatma gönderilir."
                       : "Bağlantı düzelince ayrıca bilgilendirileceksiniz. Bu hatırlatma günde en fazla bir kez gönderilir.", muted: true);
        }

        var panel = PanelUrl(siteBase);
        var html = $@"
{ReservationNotificationService.EmailHeader("ltr", ReservationNotificationService.StaffBrand(string.IsNullOrWhiteSpace(hotel) ? SiteBranding.ProductName : hotel))}
<div style='text-align:center; margin-bottom:25px;'>
    <div style='font-size:40px;'>{icon}</div>
    <h1 style='color:{color}; margin:10px 0 5px; font-size:20px;'>{E(title)}</h1>
    <p style='color:#666; font-size:13px;'>{E(lead)}</p>
</div>

<div style='background:#f8f9fa; border-radius:12px; padding:20px; margin-bottom:20px;'>
    <table style='width:100%; border-collapse:collapse;'>
        {rows}
    </table>
</div>
{body}
{(panel == null ? "" : $@"
<div style='text-align:center; margin-top:20px;'>
    <a href='{E(panel)}' style='display:inline-block; padding:10px 24px; background:{ReservationNotificationService.StaffPrimary}; color:#ffffff; text-decoration:none; border-radius:8px; font-size:13px; font-weight:600;'>
        Kanal Yönetimini Aç
    </a>
</div>")}

{ReservationNotificationService.EmailFooter(new Dictionary<string, string>(), new Dictionary<string, string?>(settings), includeContactInfo: false,
    brand: ReservationNotificationService.StaffBrand(string.IsNullOrWhiteSpace(hotel) ? SiteBranding.ProductName : hotel))}";
        return (subject, html);
    }

    internal static string CauseText(ChannexOutageCause cause) => cause switch
    {
        ChannexOutageCause.ApiKey => "Channex API anahtarı geçersiz veya yetkisi kaldırılmış.",
        ChannexOutageCause.Timeout => "Channex zamanında yanıt vermiyor.",
        ChannexOutageCause.Connection => "Channex'e bağlanılamıyor.",
        _ => "Channex ile eşitleme tamamlanamıyor."
    };

    private static string Paragraph(string text, bool encode = true, bool muted = false) =>
        $"<p style='font-size:{(muted ? "12px; color:#888" : "14px; color:#333")}; line-height:1.5; margin:0 0 12px;'>"
        + (encode ? WebUtility.HtmlEncode(text) : text) + "</p>";

    // Panel düğmesi yalnız otelin platformdaki adresiyle (docs/TENANT_PLATFORM_ONBOARDING.md "Site adresi") basılır; adres yoksa düğme yok.
    private static string? PanelUrl(string? siteBase)
    {
        var baseUrl = siteBase?.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(baseUrl)
            || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var site) || (site.Scheme != Uri.UriSchemeHttp && site.Scheme != Uri.UriSchemeHttps))
            return null;
        return baseUrl + "/admin/ChannelManager";
    }
}
