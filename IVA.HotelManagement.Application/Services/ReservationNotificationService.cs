using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Application.Services;

public class ReservationNotificationService : IReservationNotificationService
{
    private readonly IServiceProvider _services;
    private readonly ILogger<ReservationNotificationService> _logger;

    public ReservationNotificationService(
        IServiceProvider services,
        ILogger<ReservationNotificationService> logger)
    {
        _services = services;
        _logger = logger;
    }

    // "Online Öde" düğmesi, bağlantısı çalışmayacak otelin e-postasına basılmasın: bayrak gerçek durumla değiştirilir.
    private async Task<Dictionary<string, string?>> SettingsForGuestMailAsync(ISiteSettingService settingService)
    {
        var settings = await SettingsAsync(settingService);
        var onlinePayment = _services.GetService<IOnlinePaymentAvailability>();
        if (onlinePayment != null && !await onlinePayment.IsAvailableAsync())
            settings["payment_online_enabled"] = "false";
        return settings;
    }

    // Otelin platform adresi (ITenantSiteAddress, docs/TENANT_PLATFORM_ONBOARDING.md "Site adresi") ayarlarla birlikte e-posta kurucularına taşınır;
    // site_base_url ayarı okunmaz. Bu anahtar veritabanında yoktur ("@" ile başlar), yalnız bu bellek içi sözlüktedir.
    internal const string SiteAddressKey = "@tenant_site_address";

    private async Task<Dictionary<string, string?>> SettingsAsync(ISiteSettingService settingService)
    {
        var settings = await settingService.GetAllAsync();
        settings.Remove(SiteAddressKey);
        if (_services.GetService<ITenantSiteAddress>() is { } address && await address.GetBaseUrlAsync() is { Length: > 0 } baseUrl)
            settings[SiteAddressKey] = baseUrl.TrimEnd('/');
        return settings;
    }

    // Mutlak bağlantının kökü. null ise bağlantı/düğme basılmaz; example.com gibi bir yer tutucuya düşülmez.
    private static string? SiteBase(IReadOnlyDictionary<string, string?> settings) =>
        settings.GetValueOrDefault(SiteAddressKey) is { Length: > 0 } baseUrl ? baseUrl : null;

    // ===================================================================
    // YENİ REZERVASYON
    // ===================================================================

    public async Task NotifyNewReservationAsync(int reservationId, string? guestLang = null, bool isUpdate = false)
    {
        var emailService = _services.GetRequiredService<IEmailService>();
        var mailConfiguration = _services.GetRequiredService<IMailConfigurationService>();

        if (!await EmailEnabledAsync(emailService)) return;

        var context = _services.GetRequiredService<ApplicationDbContext>();
        var translationService = _services.GetRequiredService<ITranslationService>();
        var languageService = _services.GetRequiredService<ILanguageService>();
        var settingService = _services.GetRequiredService<ISiteSettingService>();

        var reservation = await context.Reservations
            .Include(r => r.Room)
            .FirstOrDefaultAsync(r => r.Id == reservationId);

        if (reservation == null) return;

        var lang = await ResolveLangAsync(languageService, guestLang);
        var settings = await SettingsForGuestMailAsync(settingService);

        // 1) Misafire onay e-postası (misafirin dilinde)
        if (!string.IsNullOrWhiteSpace(reservation.GuestEmail))
        {
            try
            {
                var t = await translationService.GetTranslationsForLanguageAsync(lang);
                var isRtl = await IsRtlAsync(languageService, lang);

                var subject = GetT(t, "email.new_reservation.subject", "Rezervasyon Onayı - Hotel Management");
                var tax = await TaxPolicyLoader.BreakdownAsync(context, new[] { reservation });
                var html = BuildNewReservationGuestEmail(reservation, t, isRtl, settings, tax,
                    showPlanName: await IsDefaultLangAsync(languageService, lang));

                await SendEmailAsync(emailService,
                    reservation.GuestEmail,
                    reservation.GuestName,
                    subject,
                    html);
            }
            catch (Exception ex) when (!_services.GetRequiredService<NotificationDeliveryContext>().IsOutboxDelivery)
            {
                _logger.LogError(ex, "Misafir onay e-postası gönderilemedi: Rez#{Id}", reservationId);
            }
        }

        // 2) Admin'e bildirim (her zaman Türkçe) - birden fazla admin e-postası desteklenir
        var adminEmails = (await mailConfiguration.GetSettingsAsync()).GetAdminEmails();
        if (SettingEnabled(settings, "notify_new_reservation") && adminEmails.Any())
        {
            var t = await translationService.GetTranslationsForLanguageAsync("tr");

            var subject = isUpdate
                ? $"Rezervasyon Güncellendi #{reservation.Id} - {reservation.GuestName}"
                : $"Yeni Rezervasyon #{reservation.Id} - {reservation.GuestName}";

            var lookups = _services.GetService<ILookupService>() ?? new LookupService(context);
            var html = BuildNewReservationAdminEmail(reservation, t, settings, isUpdate,
                await lookups.GetNamesAsync(LookupKind.ReservationSource), await lookups.GetNamesAsync(LookupKind.PaymentMethod));

            foreach (var adminEmail in adminEmails)
            {
                try
                {
                    await SendEmailAsync(emailService,
                           adminEmail,
                           "Hotel Admin",
                           subject,
                           html);
                }
                catch (Exception ex) when (!_services.GetRequiredService<NotificationDeliveryContext>().IsOutboxDelivery)
                {
                    _logger.LogError(ex, "Admin bildirim e-postası gönderilemedi ({Email}): Rez#{Id}", adminEmail, reservationId);
                }
            }
        }
    }

    // ===================================================================
    // YENİ GRUP REZERVASYONU
    // ===================================================================
    public async Task NotifyGroupReservationAsync(List<int> reservationIds, string? guestLang = null, bool isUpdate = false)
    {
        if (reservationIds == null || !reservationIds.Any()) return;

        var emailService = _services.GetRequiredService<IEmailService>();
        var mailConfiguration = _services.GetRequiredService<IMailConfigurationService>();
        if (!await EmailEnabledAsync(emailService)) return;

        var context = _services.GetRequiredService<ApplicationDbContext>();
        var translationService = _services.GetRequiredService<ITranslationService>();
        var languageService = _services.GetRequiredService<ILanguageService>();
        var settingService = _services.GetRequiredService<ISiteSettingService>();

        var reservations = await context.Reservations
            .Include(r => r.Room)
            .Where(r => reservationIds.Contains(r.Id))
            .ToListAsync();

        if (!reservations.Any()) return;

        var primary = reservations.First();
        var lang = await ResolveLangAsync(languageService, guestLang);
        var settings = await SettingsForGuestMailAsync(settingService);
        var isRtl = await IsRtlAsync(languageService, lang);
        var t = await translationService.GetTranslationsForLanguageAsync(lang);
        var tTr = await translationService.GetTranslationsForLanguageAsync("tr");

        // Toplam tutar
        var totalPrice = reservations.Sum(r => r.TotalPrice);
        var totalGuests = reservations.Sum(r => r.TotalGuestCount);

        // ===== MİSAFİRE TEK MAIL =====
        if (!string.IsNullOrWhiteSpace(primary.GuestEmail))
        {
            try
            {
                var tax = await TaxPolicyLoader.BreakdownAsync(context, reservations);
                var html = BuildGroupReservationGuestEmail(reservations, totalPrice, totalGuests, t, isRtl, settings, isUpdate, tax,
                    showPlanName: await IsDefaultLangAsync(languageService, lang), lang: lang);
                var subject = isUpdate
                         ? GetT(t, "email.new_reservation.subject_update", "Rezervasyon Güncellendi - Hotel Management")
                         : GetT(t, "email.new_reservation.subject", "Rezervasyon Onayı - Hotel Management");

                await SendEmailAsync(emailService, primary.GuestEmail, primary.GuestName, subject, html);
            }
            catch (Exception ex) when (!_services.GetRequiredService<NotificationDeliveryContext>().IsOutboxDelivery)
            {
                _logger.LogError(ex, "Grup misafir maili gönderilemedi. PrimaryId={Id}", primary.Id);
            }
        }

        // ===== ADMİNE TEK MAIL =====
        var adminEmails = (await mailConfiguration.GetSettingsAsync()).GetAdminEmails();
        if (SettingEnabled(settings, "notify_new_reservation") && adminEmails.Any())
        {
            try
            {
                var lookups = _services.GetService<ILookupService>() ?? new LookupService(context);
                var html = BuildGroupReservationAdminEmail(reservations, totalPrice, totalGuests, tTr, settings, isUpdate,
                    await lookups.GetNamesAsync(LookupKind.PaymentMethod));
                var subject = isUpdate
                    ? $"Grup Rezervasyon Güncellendi #{string.Join("+", reservationIds)} - {primary.GuestName}"
                    : $"Yeni Grup Rezervasyon #{string.Join("+", reservationIds)} - {primary.GuestName}";

                foreach (var adminEmail in adminEmails)
                    await SendEmailAsync(emailService, adminEmail, "Hotel Admin", subject, html);
            }
            catch (Exception ex) when (!_services.GetRequiredService<NotificationDeliveryContext>().IsOutboxDelivery)
            {
                _logger.LogError(ex, "Grup admin maili gönderilemedi.");
            }
        }
    }

    // ===================================================================
    // DURUM DEĞİŞİKLİĞİ
    // ===================================================================

    public async Task NotifyStatusChangedAsync(int reservationId, string oldStatus, string newStatus, string? guestLang = null)
    {
        if (newStatus == nameof(ReservationStatus.NoShow) || oldStatus == nameof(ReservationStatus.NoShow))
            return;
        var emailService = _services.GetRequiredService<IEmailService>();

        if (!await EmailEnabledAsync(emailService)) return;

        var context = _services.GetRequiredService<ApplicationDbContext>();
        var translationService = _services.GetRequiredService<ITranslationService>();
        var languageService = _services.GetRequiredService<ILanguageService>();
        var settingService = _services.GetRequiredService<ISiteSettingService>();

        var reservation = await context.Reservations
            .Include(r => r.Room)
            .FirstOrDefaultAsync(r => r.Id == reservationId);

        if (reservation == null || string.IsNullOrWhiteSpace(reservation.GuestEmail)) return;

        try
        {
            // Admin panelden geliyorsa guestLang null olabilir → varsayılan dil
            var lang = await ResolveLangAsync(languageService, guestLang);
            var t = await translationService.GetTranslationsForLanguageAsync(lang);
            var isRtl = await IsRtlAsync(languageService, lang);
            var settings = await SettingsAsync(settingService);
            if (string.Equals(newStatus, ReservationStatus.Cancelled.ToString(), StringComparison.OrdinalIgnoreCase)
                && !SettingEnabled(settings, "notify_cancellation"))
                return;

            var subject = GetT(t, "email.status_changed.subject", "Rezervasyon Durumu Güncellendi - Hotel Management");
            var html = BuildStatusChangedEmail(reservation, oldStatus, newStatus, t, isRtl, settings);

            await SendEmailAsync(emailService,
                reservation.GuestEmail,
                reservation.GuestName,
                subject,
                html);
        }
        catch (Exception ex) when (!_services.GetRequiredService<NotificationDeliveryContext>().IsOutboxDelivery)
        {
            _logger.LogError(ex, "Durum değişikliği e-postası gönderilemedi: Rez#{Id}", reservationId);
        }
    }

    // ===================================================================
    // CHECK-IN HATIRLATMA
    // ===================================================================

    public async Task SendCheckInRemindersAsync()
    {
        var emailService = _services.GetRequiredService<IEmailService>();
        var mailConfiguration = _services.GetRequiredService<IMailConfigurationService>();

        if (!await EmailEnabledAsync(emailService)) return;

        var context = _services.GetRequiredService<ApplicationDbContext>();
        var translationService = _services.GetRequiredService<ITranslationService>();
        var languageService = _services.GetRequiredService<ILanguageService>();
        var settingService = _services.GetRequiredService<ISiteSettingService>();

        var smtpSettings = await mailConfiguration.GetSettingsAsync();
        var notificationSettings = await settingService.GetAllAsync();
        if (!SettingEnabled(notificationSettings, "notify_checkin_reminder")) return;
        var delivery = _services.GetRequiredService<NotificationDeliveryContext>();
        var today = delivery.BusinessDate ?? DateOnly.FromDateTime(TenantTimeZone.NowIn(_services.GetRequiredService<ITenantContext>().Tenant.TimeZoneId));
        var reminderDate = today.ToDateTime(TimeOnly.MinValue).AddDays(smtpSettings.ReminderDaysBefore);

        var reservations = await context.Reservations
            .Include(r => r.Room)
            .Where(r => r.CheckInDate.Date == reminderDate
                && r.Status == ReservationStatus.Confirmed
                && !string.IsNullOrEmpty(r.GuestEmail))
            .ToListAsync();

        _logger.LogInformation("Check-in hatırlatma: {Count} rezervasyon bulundu ({Date})",
            reservations.Count, reminderDate.ToString("dd.MM.yyyy"));

        // Hatırlatmalar varsayılan dilde gönderilir
        var defaultLang = await languageService.GetDefaultLanguageAsync();
        var lang = defaultLang?.Code ?? "tr";
        var settings = await SettingsAsync(settingService);

        foreach (var reservation in reservations)
        {
            try
            {
                var t = await translationService.GetTranslationsForLanguageAsync(lang);
                var isRtl = await IsRtlAsync(languageService, lang);

                var subject = GetT(t, "email.reminder.subject", "Check-in Hatırlatma - Hotel Management");
                var html = BuildReminderEmail(reservation, t, isRtl, settings);

                await SendEmailAsync(emailService,
                    reservation.GuestEmail!,
                    reservation.GuestName,
                    subject,
                    html);
            }
            catch (Exception ex) when (!_services.GetRequiredService<NotificationDeliveryContext>().IsOutboxDelivery)
            {
                _logger.LogError(ex, "Hatırlatma e-postası gönderilemedi: Rez#{Id}", reservation.Id);
            }
        }
    }

    // ===================================================================
    // iCAL REZERVASYON BİLDİRİMİ (Airbnb / Booking.com) — sadece admin
    // ===================================================================
    public async Task NotifyICalReservationAsync(int reservationId, string source, bool isCancelled)
    {
        var emailService = _services.GetRequiredService<IEmailService>();
        var mailConfiguration = _services.GetRequiredService<IMailConfigurationService>();
        if (!await EmailEnabledAsync(emailService)) return;

        var context = _services.GetRequiredService<ApplicationDbContext>();
        var settingService = _services.GetRequiredService<ISiteSettingService>();

        var reservation = await context.Reservations
            .Include(r => r.Room)
            .FirstOrDefaultAsync(r => r.Id == reservationId);

        if (reservation == null) return;

        var settings = await SettingsAsync(settingService);
        if (!SettingEnabled(settings, "notify_ical")) return;
        var adminEmails = (await mailConfiguration.GetSettingsAsync()).GetAdminEmails();
        if (!adminEmails.Any()) return;

        var baseUrl = SiteBase(settings);
        var panelUrl = baseUrl == null ? null : $"{baseUrl}/Admin/ReservationManagement/Detail/{reservation.Id}";

        var icon = isCancelled ? "❌" : "🔔";
        var title = isCancelled
            ? $"{source} Rezervasyon İptal Edildi"
            : $"{source} Yeni Rezervasyon Geldi";
        var subtitle = isCancelled
            ? $"{source} üzerinden bir rezervasyon iptal edildi."
            : $"{source} üzerinden otomatik senkronize edilen yeni rezervasyon.";
        var subject = isCancelled
            ? $"{source} İptal: {reservation.Room.Name} | {reservation.CheckInDate:dd.MM.yyyy} - {reservation.CheckOutDate:dd.MM.yyyy}"
            : $"{source} Yeni Rez: {reservation.Room.Name} | {reservation.CheckInDate:dd.MM.yyyy} - {reservation.CheckOutDate:dd.MM.yyyy}";

        var html = $@"
{EmailHeader("ltr", StaffBrand(settings))}
<div style='text-align:center; margin-bottom:25px;'>
    <div style='font-size:40px;'>{icon}</div>
    <h1 style='color:#1B2A4A; margin:10px 0 5px; font-size:20px;'>{title}</h1>
    <p style='color:#666; font-size:13px;'>{subtitle}</p>
</div>

<div style='background:#f8f9fa; border-radius:12px; padding:20px; margin-bottom:20px;'>
    <table style='width:100%; border-collapse:collapse;'>
        {DetailRow("Kaynak", source, "left")}
        {DetailRow("Oda", $"{reservation.Room.Name} ({reservation.Room.RoomCode})", "left")}
        {DetailRow("Giriş", reservation.CheckInDate.ToString("dd.MM.yyyy dddd"), "left")}
        {DetailRow("Çıkış", reservation.CheckOutDate.ToString("dd.MM.yyyy dddd"), "left")}
        {DetailRow("Gece", reservation.NightCount.ToString(), "left")}
        {DetailRow("Durum", isCancelled ? "❌ İptal Edildi" : "✅ Onaylandı", "left", true)}
        {(string.IsNullOrEmpty(reservation.Notes) ? "" : DetailRow("Not", reservation.Notes, "left"))}
    </table>
</div>

{(panelUrl == null ? "" : $@"<div style='text-align:center;'>
    <a href='{panelUrl}' style='display:inline-block; padding:10px 24px; background:#1B2A4A; color:#ffffff; text-decoration:none; border-radius:8px; font-size:13px; font-weight:600;'>
        Panelde Görüntüle
    </a>
</div>")}

{EmailFooter(new Dictionary<string, string>(), settings, includeContactInfo: false)}";

        foreach (var adminEmail in adminEmails)
        {
            try
            {
                await SendEmailAsync(emailService, adminEmail, "Hotel Admin", subject, html);
            }
            catch (Exception ex) when (!_services.GetRequiredService<NotificationDeliveryContext>().IsOutboxDelivery)
            {
                _logger.LogError(ex, "iCal bildirim e-postası gönderilemedi ({Email}): Rez#{Id}",
                    adminEmail, reservationId);
            }
        }
    }

    public async Task NotifyBookingBlockedDateAsync(
        string roomCode, string roomName, DateTime checkIn, DateTime checkOut, string addReservationUrl)
    {
        var emailService = _services.GetRequiredService<IEmailService>();
        var mailConfiguration = _services.GetRequiredService<IMailConfigurationService>();
        if (!await EmailEnabledAsync(emailService)) return;

        var settingService = _services.GetRequiredService<ISiteSettingService>();
        var settings = await settingService.GetAllAsync();
        if (!SettingEnabled(settings, "notify_ical")) return;

        var adminEmails = (await mailConfiguration.GetSettingsAsync()).GetAdminEmails();
        if (!adminEmails.Any()) return;

        var nights = (checkOut - checkIn).Days;
        var subject = $"Booking Blok: {roomName} | {checkIn:dd.MM.yyyy} - {checkOut:dd.MM.yyyy}";

        var html = $@"
{EmailHeader("ltr", StaffBrand(settings))}
<div style='text-align:center; margin-bottom:25px;'>
    <div style='font-size:40px;'>📅</div>
    <h1 style='color:#1B2A4A; margin:10px 0 5px; font-size:20px;'>Booking Takviminde Yeni Blok</h1>
    <p style='color:#666; font-size:13px;'>
        Booking.com'un ücretsiz takvim entegrasyonu gerçek rezervasyon ile manuel
        kapatmayı ayırt edemiyor, bu yüzden sistem bu tarihleri sadece bloke etti.
        Eğer bu gerçek bir misafir rezervasyonuysa, aşağıdaki bağlantıdan hızlıca ekleyebilirsiniz.
    </p>
</div>

<div style='background:#f8f9fa; border-radius:12px; padding:20px; margin-bottom:20px;'>
    <table style='width:100%; border-collapse:collapse;'>
        {DetailRow("Oda", $"{roomName} ({roomCode})", "left")}
        {DetailRow("Giriş", checkIn.ToString("dd.MM.yyyy dddd"), "left")}
        {DetailRow("Çıkış", checkOut.ToString("dd.MM.yyyy dddd"), "left")}
        {DetailRow("Gece", nights.ToString(), "left", true)}
    </table>
</div>

{(!(Uri.TryCreate(addReservationUrl, UriKind.Absolute, out var addUri) && (addUri.Scheme == Uri.UriSchemeHttps || addUri.Scheme == Uri.UriSchemeHttp)) ? "" : $@"<div style='text-align:center;'>
    <a href='{addReservationUrl}' style='display:inline-block; padding:10px 24px; background:#1B2A4A; color:#ffffff; text-decoration:none; border-radius:8px; font-size:13px; font-weight:600;'>
        Bu Tarihe Rezervasyon Ekle
    </a>
</div>")}

{EmailFooter(new Dictionary<string, string>(), settings, includeContactInfo: false)}";

        foreach (var adminEmail in adminEmails)
        {
            try
            {
                await SendEmailAsync(emailService, adminEmail, "Hotel Admin", subject, html);
            }
            catch (Exception ex) when (!_services.GetRequiredService<NotificationDeliveryContext>().IsOutboxDelivery)
            {
                _logger.LogError(ex, "Booking blok bildirim e-postası gönderilemedi ({Email}): {RoomCode} {CheckIn}-{CheckOut}",
                    adminEmail, roomCode, checkIn, checkOut);
            }
        }
    }



    private string BuildNewReservationGuestEmail(Reservation res, Dictionary<string, string> t, bool isRtl, Dictionary<string, string?> settings,
        TaxBreakdown? tax = null, bool showPlanName = true)
    {
        var brand = GuestBrand(settings);
        var dir = isRtl ? "rtl" : "ltr";
        var align = isRtl ? "right" : "left";

        var isConfirmed = res.Status == ReservationStatus.Confirmed;

        var titleText = isConfirmed
            ? GetT(t, "email.new_reservation.title_confirmed", "Rezervasyonunuz Onaylandı!")
            : GetT(t, "email.new_reservation.title", "Rezervasyonunuz Alındı!");

        var messageText = isConfirmed
            ? ConfirmedMessage(t, res.PaidAmount)
            : GetT(t, "email.new_reservation.message", "En kısa sürede sizinle iletişime geçeceğiz.");

        // Ödeme bekleyen rezervasyonlar için zaman aşımı uyarısı
        string paymentTimeoutNote = "";
        if (res.Status == ReservationStatus.Pending)
        {
            if (DepositShortfallNote([res], t) is { } shortfallNote)
                paymentTimeoutNote = shortfallNote
                    + (res.PaymentMethod == PaymentMethods.BankTransfer ? BankDetailsHtml(settings, t) : "");
            else if (res.PaymentMethod == PaymentMethods.BankTransfer)
            {
                var hours = settings.GetValueOrDefault("reservation_timeout_banktransfer_hours") ?? "2";
                paymentTimeoutNote = string.Format(
                    GetT(t, "confirmation.pending_note_banktransfer", "Lütfen ödemeyi {0} saat içinde tamamlayın."), hours)
                    + BankDetailsHtml(settings, t);
            }
            else if (res.PaymentMethod == PaymentMethods.WesternUnion)
            {
                var hours = settings.GetValueOrDefault("reservation_timeout_westernunion_hours") ?? "6";
                paymentTimeoutNote = string.Format(
                    GetT(t, "confirmation.pending_note_westernunion", "Lütfen ödemeyi {0} saat içinde tamamlayın."), hours);
            }
        }

        // Online ödeme butonu (Pending + BankTransfer/WesternUnion + online ödeme aktifse)
        string onlinePayButton = "";
        var onlinePaymentEnabled = settings.GetValueOrDefault("payment_online_enabled") == "true";
        if (res.Status == ReservationStatus.Pending
            && onlinePaymentEnabled && SiteBase(settings) is { } payBase
            && (res.PaymentMethod == PaymentMethods.BankTransfer || res.PaymentMethod == PaymentMethods.WesternUnion))
        {
            var payUrl = $"{payBase}/Payment/Checkout/{res.Id}{GuestAccessTokens.Query(res.GuestAccessToken)}";

            onlinePayButton = $@"
<div style='text-align:center; margin-bottom:20px;'>
    <a href='{payUrl}' style='display:inline-block; padding:12px 28px; background:{brand.Primary}; color:{brand.Ink}; text-decoration:none; border-radius:8px; font-size:14px; font-weight:600;'>
        💳 {GetT(t, "payment.online_pay_button", "Online Öde")}
    </a>
</div>";
        }

        // PDF indirme butonu (Confirmed ise)
        string pdfDownloadButton = "";
        if (isConfirmed && SiteBase(settings) is { } baseUrl)
        {
            var pdfUrl = $"{baseUrl}/Reservation/ConfirmationPdf/{res.Id}{GuestAccessTokens.Query(res.GuestAccessToken)}";

            pdfDownloadButton = $@"
<div style='text-align:center; margin-bottom:20px;'>
    <a href='{pdfUrl}' style='display:inline-block; padding:12px 28px; background:{brand.Primary}; color:{brand.Ink}; text-decoration:none; border-radius:8px; font-size:14px; font-weight:600;'>
        📄 {GetT(t, "pdf.download_button", "Rezervasyon Onayını İndir (PDF)")}
    </a>
</div>";
        }

        return $@"
{EmailHeader(dir, brand)}
<div style='text-align:center; margin-bottom:30px;'>
    <div style='font-size:48px;'>🏨</div>
    <h1 style='color:{brand.Title}; margin:10px 0 5px; font-size:22px;'>
        {titleText}
    </h1>
    <p style='color:#666; font-size:14px; margin:0;'>
        {messageText}
    </p>
</div>

<div style='background:#f8f9fa; border-radius:12px; padding:20px; margin-bottom:20px;'>
    <table style='width:100%; border-collapse:collapse;' dir='{dir}'>
        {DetailRow(GetT(t, "email.field.reservation_no", "Rezervasyon No"), $"#{res.Id}", align)}
        {DetailRow(GetT(t, "email.field.villa", "Oda"), $"{res.Room.Name} (Oda {res.Room.RoomCode})", align)}
        {PlanRows(res, t, align, showPlanName)}
        {DetailRow(GetT(t, "email.field.guest", "Misafir"), res.GuestName, align)}
        {DetailRow(GetT(t, "email.field.guest_count", "Misafir Sayısı"), FormatGuestCounts(res, t), align)}
        {DetailRow(GetT(t, "email.field.checkin", "Giriş"), res.CheckInDate.ToString("dd MMMM yyyy, dddd"), align)}
        {DetailRow(GetT(t, "email.field.checkout", "Çıkış"), res.CheckOutDate.ToString("dd MMMM yyyy, dddd"), align)}
        {DetailRow(GetT(t, "email.field.nights", "Gece Sayısı"), res.NightCount.ToString(), align)}
        {DetailRow(GetT(t, "email.field.total", "Toplam Tutar"), $"₺{MoneyFormat.Display(res.TotalPrice)}", align, true, brand.Title)}
        {TaxRows(tax, t, align)}
    </table>
</div>

{(string.IsNullOrEmpty(res.Notes) ? "" : $@"
<div style='background:#fff3cd; border-radius:8px; padding:12px 16px; margin-bottom:20px; font-size:13px;'>
    <strong>📝 {GetT(t, "email.field.notes", "Notlar")}:</strong> {res.Notes}
</div>")}

{(string.IsNullOrEmpty(paymentTimeoutNote) ? "" : $@"
<div style='background:#fff3cd; border-radius:8px; padding:14px; text-align:center; font-size:13px; color:#856404; margin-bottom:20px;'>
    ⏰ {paymentTimeoutNote}
</div>")}

{onlinePayButton}

{pdfDownloadButton}

{BuildTrackingLinkBlock(res, t, settings)}

<div style='background:#e8f5e9; border-radius:8px; padding:14px; text-align:center; font-size:13px; color:#2e7d32;'>
    ℹ️ {StayInfoLine(t, settings, res)}
</div>

{EmailFooter(t, settings, brand: brand)}";
    }
    // Kaynak ve ödeme yöntemi adları Tanım Listeleri'nden (Heritage; yönetici e-postası panel dilinde).
    private string BuildNewReservationAdminEmail(Reservation res, Dictionary<string, string> t, Dictionary<string, string?> settings, bool isUpdate,
        LookupNames sources, LookupNames payments)
    {
        var baseUrl = SiteBase(settings);
        var panelUrl = baseUrl == null ? null : $"{baseUrl}/Admin/ReservationManagement/Detail/{res.Id}";

        var icon = isUpdate ? "🔄" : "🔔";
        var title = isUpdate ? "Rezervasyon Güncellendi" : "Yeni Rezervasyon Bildirimi";
        var subtitle = isUpdate
            ? "Bir rezervasyonun bilgileri güncellendi (ör. ödeme yöntemi/durumu)."
            : "Web sitesinden yeni bir rezervasyon alındı.";

        return $@"
{EmailHeader("ltr", StaffBrand(settings))}
<div style='text-align:center; margin-bottom:25px;'>
    <div style='font-size:40px;'>{icon}</div>
    <h1 style='color:#1B2A4A; margin:10px 0 5px; font-size:20px;'>{title}</h1>
    <p style='color:#666; font-size:13px;'>{subtitle}</p>
</div>

<div style='background:#f8f9fa; border-radius:12px; padding:20px; margin-bottom:20px;'>
    <table style='width:100%; border-collapse:collapse;'>
        {DetailRow("Rezervasyon No", $"#{res.Id}", "left")}
        {DetailRow("Oda", $"{res.Room.Name} ({res.Room.RoomCode})", "left")}
        {PlanRowsTurkish(res)}
        {DetailRow("Misafir", res.GuestName, "left")}
        {DetailRow("Telefon", res.GuestPhone ?? "-", "left")}
        {DetailRow("E-posta", res.GuestEmail ?? "-", "left")}
        {DetailRow("Misafir", $"{res.GuestCount} yetişkin, {res.ChildCount} çocuk", "left")}
        {DetailRow("Giriş", res.CheckInDate.ToString("dd.MM.yyyy"), "left")}
        {DetailRow("Çıkış", res.CheckOutDate.ToString("dd.MM.yyyy"), "left")}
        {DetailRow("Gece", res.NightCount.ToString(), "left")}
        {DetailRow("Tutar", $"₺{MoneyFormat.Display(res.TotalPrice)}", "left", true)}
        {DetailRow("Kaynak", sources[res.Source], "left")}
        {DetailRow("Ödeme Yöntemi", payments[res.PaymentMethod], "left")}
        {DetailRow("Durum", res.Status.ToString(), "left")}
    </table>
</div>

{(panelUrl == null ? "" : $@"<div style='text-align:center;'>
    <a href='{panelUrl}' style='display:inline-block; padding:10px 24px; background:#1B2A4A; color:#ffffff; text-decoration:none; border-radius:8px; font-size:13px; font-weight:600;'>
        Panelde Görüntüle
    </a>
</div>")}

{EmailFooter(t, settings, includeContactInfo: false)}";
    }

    private string BuildStatusChangedEmail(Reservation res, string oldStatus, string newStatus, Dictionary<string, string> t, bool isRtl, Dictionary<string, string?> settings)
    {
        var brand = GuestBrand(settings);
        var dir = isRtl ? "rtl" : "ltr";
        var align = isRtl ? "right" : "left";

        var statusEmoji = newStatus switch
        {
            "Confirmed" => "✅",
            "CheckedIn" => "🏠",
            "CheckedOut" => "👋",
            "Cancelled" => "❌",
            _ => "📋"
        };

        var localizedStatus = GetT(t, $"enum.status.{newStatus.ToLower()}", newStatus);

        // PDF indirme butonu (Confirmed'a geçişte)
        string pdfDownloadButton = "";
        if (newStatus == "Confirmed" && SiteBase(settings) is { } baseUrl)
        {
            var pdfUrl = $"{baseUrl}/Reservation/ConfirmationPdf/{res.Id}{GuestAccessTokens.Query(res.GuestAccessToken)}";

            pdfDownloadButton = $@"
<div style='text-align:center; margin-bottom:20px;'>
    <a href='{pdfUrl}' style='display:inline-block; padding:12px 28px; background:{brand.Primary}; color:{brand.Ink}; text-decoration:none; border-radius:8px; font-size:14px; font-weight:600;'>
        📄 {GetT(t, "pdf.download_button", "Rezervasyon Onayını İndir (PDF)")}
    </a>
</div>";
        }

        return $@"
{EmailHeader(dir, brand)}
<div style='text-align:center; margin-bottom:30px;'>
    <div style='font-size:48px;'>{statusEmoji}</div>
    <h1 style='color:{brand.Title}; margin:10px 0 5px; font-size:22px;'>
        {GetT(t, "email.status_changed.title", "Rezervasyon Durumunuz Güncellendi")}
    </h1>
    <p style='color:#666; font-size:14px;'>
        {GetT(t, "email.field.reservation_no", "Rezervasyon No")}: <strong>#{res.Id}</strong>
    </p>
</div>

<div style='text-align:center; margin-bottom:25px;'>
    <span style='display:inline-block; padding:8px 20px; background:#f1f3f5; border-radius:20px; font-size:16px; font-weight:600; color:{brand.Title};'>
        {localizedStatus}
    </span>
</div>

<div style='background:#f8f9fa; border-radius:12px; padding:20px; margin-bottom:20px;'>
    <table style='width:100%; border-collapse:collapse;' dir='{dir}'>
        {DetailRow(GetT(t, "email.field.villa", "Oda"), $"{res.Room.Name}", align)}
        {DetailRow(GetT(t, "email.field.checkin", "Giriş"), res.CheckInDate.ToString("dd MMMM yyyy"), align)}
        {DetailRow(GetT(t, "email.field.checkout", "Çıkış"), res.CheckOutDate.ToString("dd MMMM yyyy"), align)}
        {DetailRow(GetT(t, "email.field.total", "Toplam"), $"₺{MoneyFormat.Display(res.TotalPrice)}", align)}
    </table>
</div>

{pdfDownloadButton}

{EmailFooter(t, settings, brand: brand)}";
    }
    private string BuildReminderEmail(Reservation res, Dictionary<string, string> t, bool isRtl, Dictionary<string, string?> settings)
    {
        var brand = GuestBrand(settings);
        var dir = isRtl ? "rtl" : "ltr";
        var align = isRtl ? "right" : "left";

        return $@"
{EmailHeader(dir, brand)}
<div style='text-align:center; margin-bottom:30px;'>
    <div style='font-size:48px;'>⏰</div>
    <h1 style='color:{brand.Title}; margin:10px 0 5px; font-size:22px;'>
        {GetT(t, "email.reminder.title", "Check-in Hatırlatması")}
    </h1>
    <p style='color:#666; font-size:14px;'>
        {GetT(t, "email.reminder.message", "Yarın sizi bekliyoruz!")}
    </p>
</div>

<div style='background:#f8f9fa; border-radius:12px; padding:20px; margin-bottom:20px;'>
    <table style='width:100%; border-collapse:collapse;' dir='{dir}'>
        {DetailRow(GetT(t, "email.field.villa", "Oda"), $"{res.Room.Name} (Oda {res.Room.RoomCode})", align)}
        {PlanRows(res, t, align, showPlanName: false)}
        {DetailRow(GetT(t, "email.field.checkin", "Giriş"), res.CheckInDate.ToString("dd MMMM yyyy, dddd"), align)}
        {DetailRow(GetT(t, "email.field.checkout", "Çıkış"), res.CheckOutDate.ToString("dd MMMM yyyy, dddd"), align)}
        {DetailRow(GetT(t, "email.field.nights", "Gece"), res.NightCount.ToString(), align)}
        {DetailRow(GetT(t, "email.field.guest_count", "Misafir"), FormatGuestCounts(res, t), align)}
    </table>
</div>

<div style='background:#e3f2fd; border-radius:8px; padding:14px; font-size:13px; color:#1565c0;'>
    🕐 {GetT(t, "email.reminder.checkin_info", "Giriş saati 14:00'tür. Erken veya geç giriş için lütfen bizimle iletişime geçin.")}
</div>

{EmailFooter(t, settings, brand: brand)}";
    }

    public async Task NotifyAgencyCancellationAsync(int reservationId)
    {
        var email = _services.GetRequiredService<IEmailService>();
        if (!await EmailEnabledAsync(email)) return;
        var settings = await SettingsAsync(_services.GetRequiredService<ISiteSettingService>());
        if (!SettingEnabled(settings, "notify_cancellation")) return;

        var db = _services.GetRequiredService<ApplicationDbContext>();
        var reservation = await db.Reservations.AsNoTracking().Include(r => r.Room).Include(r => r.Agency)
            .SingleOrDefaultAsync(r => r.Id == reservationId && r.AgencyId != null);
        if (reservation == null) return;

        var recipients = (await _services.GetRequiredService<IMailConfigurationService>().GetSettingsAsync()).GetAdminEmails();
        var brand = StaffBrand(settings);
        var site = SiteBase(settings);
        var url = site == null ? null : System.Net.WebUtility.HtmlEncode($"{site}/Admin/ReservationManagement/Detail/{reservation.Id}");
        var html = $"""
            {EmailHeader("ltr", brand)}
            <h2>Acente rezervasyonu iptal etti</h2>
            <p>Acente, #{reservation.Id} numaralı rezervasyonu portalından iptal etti.</p>
            <dl>
                <dt>Acente</dt><dd>{System.Net.WebUtility.HtmlEncode(reservation.Agency?.Name)}</dd>
                <dt>Misafir</dt><dd>{System.Net.WebUtility.HtmlEncode(reservation.GuestName)}</dd>
                <dt>Oda</dt><dd>{System.Net.WebUtility.HtmlEncode(reservation.Room.Name)}</dd>
                <dt>Giriş</dt><dd>{reservation.CheckInDate:dd.MM.yyyy}</dd>
                <dt>Çıkış</dt><dd>{reservation.CheckOutDate:dd.MM.yyyy}</dd>
            </dl>
            {(url == null ? "" : $"<p><a href=\"{url}\">Rezervasyonu incele</a></p>")}
            {EmailFooter(new(), settings, includeContactInfo: false, brand: brand)}
            """;
        foreach (var address in recipients)
            await SendEmailAsync(email, address, "Otel yönetimi", $"Acente iptali — Rezervasyon #{reservation.Id}", html);
    }

    public async Task SendAgencyReservationNotificationAsync(
        string adminEmail,
        string agencyName,
        string roomName,
        DateTime checkIn,
        DateTime checkOut,
        string guestName,
        int guestCount,
        bool breakfastIncluded,
        int reservationId, bool autoConfirmed = false)
    {
        try
        {
            var emailService = _services.GetRequiredService<IEmailService>();
            var settingService = _services.GetRequiredService<ISiteSettingService>();

            var settings = await SettingsAsync(settingService);
            if (!SettingEnabled(settings, "notify_new_reservation")) return;
            var baseUrl = SiteBase(settings);
            var approvalUrl = baseUrl == null ? null : autoConfirmed ? $"{baseUrl}/Admin/ReservationManagement/Detail/{reservationId}"
                : $"{baseUrl}/Admin/Agency?highlight={reservationId}"; // Acente A-a: onay bölümü (eski adres yönlenir)
            agencyName = System.Net.WebUtility.HtmlEncode(agencyName);
            guestName = System.Net.WebUtility.HtmlEncode(guestName);
            roomName = System.Net.WebUtility.HtmlEncode(roomName);
            approvalUrl = approvalUrl == null ? null : System.Net.WebUtility.HtmlEncode(approvalUrl);
            var heading = autoConfirmed ? "Acente Rezervasyonu — Onaylandı" : "Acente Rezervasyonu — Onayınız Bekleniyor";
            var explanation = autoConfirmed ? "Bu rezervasyon yetkili acente tarafından oluşturuldu ve onaylandı. Ayrı otel onayı gerekmiyor."
                : "Bu rezervasyon acente tarafından oluşturuldu ve şu an Bekliyor durumunda. Aşağıdaki bağlantıdan inceleyip onaylayabilir ya da reddedebilirsiniz.";
            var button = autoConfirmed ? "Rezervasyonu İncele" : "Rezervasyonu Onayla / İncele";

            var nights = (checkOut - checkIn).Days;
            var subject = $"{(autoConfirmed ? "Onaylandı" : "Onay Bekliyor")} — Acente Rezervasyonu ({System.Net.WebUtility.HtmlDecode(agencyName)})";

            var html = $@"
<div style='font-family:Inter,sans-serif; max-width:600px; margin:0 auto; background:#fff;'>
<div style='background:#1B2A4A; padding:20px 24px; text-align:center;'>
    <span style='color:#C9A96E; font-size:20px; font-weight:700; letter-spacing:2px;'>HOTEL</span>
    <span style='color:#fff; font-size:20px; font-weight:300; margin-left:6px;'>MANAGEMENT</span>
</div>
<div style='padding: 24px;'>
    <h2 style='color:#1B2A4A; font-size:18px; margin:0 0 8px;'>
        🏨 {heading}
    </h2>
    <p style='color:#c0392b; font-size:13px; margin:0 0 16px; font-weight:600;'>
        {explanation}
    </p>
    <table style='width:100%; border-collapse:collapse; font-size:14px;'>
        <tr style='border-bottom:1px solid #eee;'>
            <td style='padding:10px 0; color:#666; width:40%;'>Acente</td>
            <td style='padding:10px 0; font-weight:600; color:#1B2A4A;'>{agencyName}</td>
        </tr>
        <tr style='border-bottom:1px solid #eee;'>
            <td style='padding:10px 0; color:#666;'>Misafir Adı</td>
            <td style='padding:10px 0; font-weight:600;'>{guestName}</td>
        </tr>
        <tr style='border-bottom:1px solid #eee;'>
            <td style='padding:10px 0; color:#666;'>Oda</td>
            <td style='padding:10px 0;'>{roomName}</td>
        </tr>
        <tr style='border-bottom:1px solid #eee;'>
            <td style='padding:10px 0; color:#666;'>Giriş</td>
            <td style='padding:10px 0;'>{checkIn:dd MMMM yyyy}</td>
        </tr>
        <tr style='border-bottom:1px solid #eee;'>
            <td style='padding:10px 0; color:#666;'>Çıkış</td>
            <td style='padding:10px 0;'>{checkOut:dd MMMM yyyy}</td>
        </tr>
        <tr style='border-bottom:1px solid #eee;'>
            <td style='padding:10px 0; color:#666;'>Gece</td>
            <td style='padding:10px 0;'>{nights}</td>
        </tr>
        <tr style='border-bottom:1px solid #eee;'>
            <td style='padding:10px 0; color:#666;'>Kişi Sayısı</td>
            <td style='padding:10px 0;'>{guestCount}</td>
        </tr>
        <tr>
            <td style='padding:10px 0; color:#666;'>Kahvaltı</td>
            <td style='padding:10px 0;'>
                {(breakfastIncluded
                        ? "<span style='color:#2e7d32; font-weight:600;'>✓ Dahil</span>"
                        : "<span style='color:#666;'>Dahil Değil</span>")}
            </td>
        </tr>
    </table>
    {(approvalUrl == null ? "" : $@"<div style='margin-top:24px;'>
        <a href='{approvalUrl}'
           style='background:#1B2A4A; color:#fff; padding:10px 20px;
                  border-radius:6px; text-decoration:none; font-size:14px; font-weight:600;'>
            {button}
        </a>
    </div>")}
</div>
<div style='background:#f5f5f5; padding:16px; text-align:center;'>
    <p style='margin:0; font-size:11px; color:#bbb;'>© {DateTime.Now.Year} Hotel Management. Tüm hakları saklıdır.</p>
</div>
</div>";

            await SendEmailAsync(emailService, adminEmail, "Hotel Admin", subject, html);
        }
        catch (Exception ex) when (!_services.GetRequiredService<NotificationDeliveryContext>().IsOutboxDelivery)
        {
            _logger.LogError(ex, "Acente rezervasyon bildirimi gönderilemedi.");
        }
    }

    private static bool SettingEnabled(Dictionary<string, string?> settings, string key) =>
        !settings.TryGetValue(key, out var value)
        || !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);

    private string BuildGroupReservationGuestEmail(
        List<Reservation> reservations, decimal totalPrice, int totalGuests,
        Dictionary<string, string> t, bool isRtl, Dictionary<string, string?> settings, bool isUpdate, TaxBreakdown? tax = null,
        bool showPlanName = true, string lang = "tr")
    {
        var brand = GuestBrand(settings);
        var primary = reservations.First();
        var dir = isRtl ? "rtl" : "ltr";
        var align = isRtl ? "right" : "left";
        var isConfirmed = primary.Status == ReservationStatus.Confirmed;

        var titleText = isConfirmed
            ? GetT(t, "email.new_reservation.title_confirmed", "Rezervasyonunuz Onaylandı!")
            : GetT(t, "email.new_reservation.title", "Rezervasyonunuz Alındı!");

        var messageText = isConfirmed
            ? ConfirmedMessage(t, reservations.Sum(r => r.PaidAmount))
            : GetT(t, "email.new_reservation.message", "En kısa sürede sizinle iletişime geçeceğiz.");

        // Oda satırları; odaların koşulu farklıysa her odanın altında kısa koşul satırı (fiyat testi H2).
        var termsLines = GroupTermsLines(reservations, t, lang, DateTime.Today);
        var roomRows = string.Join("", reservations.Select((r, i) =>
            DetailRow(GetT(t, "email.field.villa", "Oda"),
                $"{r.Room.Name} (Oda {r.Room.RoomCode}) — ₺{MoneyFormat.Display(r.TotalPrice)} / {FormatGuestCounts(r, t)}",
                align) + PlanRows(r, t, align, showPlanName)
            + (termsLines[i] is { } terms
                ? DetailRow(GetT(t, "policy.title", "İptal ve Ön Ödeme Koşulları"), System.Net.WebUtility.HtmlEncode(terms), align)
                : "")));

        // Ödeme timeout notu
        string paymentTimeoutNote = "";
        if (primary.Status == ReservationStatus.Pending)
        {
            if (DepositShortfallNote(reservations, t) is { } shortfallNote)
                paymentTimeoutNote = shortfallNote
                    + (primary.PaymentMethod == PaymentMethods.BankTransfer ? BankDetailsHtml(settings, t) : "");
            else if (primary.PaymentMethod == PaymentMethods.BankTransfer)
            {
                var hours = settings.GetValueOrDefault("reservation_timeout_banktransfer_hours") ?? "2";
                paymentTimeoutNote = string.Format(GetT(t, "confirmation.pending_note_banktransfer", "Lütfen ödemeyi {0} saat içinde tamamlayın."), hours)
                    + BankDetailsHtml(settings, t);
            }
            else if (primary.PaymentMethod == PaymentMethods.WesternUnion)
            {
                var hours = settings.GetValueOrDefault("reservation_timeout_westernunion_hours") ?? "6";
                paymentTimeoutNote = string.Format(GetT(t, "confirmation.pending_note_westernunion", "Lütfen ödemeyi {0} saat içinde tamamlayın."), hours);
            }
        }

        // Online ödeme butonu
        string onlinePayButton = "";
        var onlineEnabled = settings.GetValueOrDefault("payment_online_enabled") == "true";
        if (primary.Status == ReservationStatus.Pending && onlineEnabled && SiteBase(settings) is { } payBase
            && (primary.PaymentMethod == PaymentMethods.BankTransfer || primary.PaymentMethod == PaymentMethods.WesternUnion))
        {
            var payUrl = $"{payBase}/Payment/Checkout/{primary.Id}{GuestAccessTokens.Query(primary.GuestAccessToken)}";
            onlinePayButton = $@"
<div style='text-align:center; margin-bottom:20px;'>
    <a href='{payUrl}' style='display:inline-block; padding:12px 28px; background:{brand.Primary}; color:{brand.Ink}; text-decoration:none; border-radius:8px; font-size:14px; font-weight:600;'>
        💳 {GetT(t, "payment.online_pay_button", "Online Öde")}
    </a>
</div>";
        }

        // PDF butonları
        string pdfButtons = "";
        if (isConfirmed && SiteBase(settings) is { } baseUrl)
        {
            pdfButtons = string.Join("", reservations.Select(r => $@"
<div style='text-align:center; margin-bottom:10px;'>
    <a href='{baseUrl}/Reservation/ConfirmationPdf/{r.Id}{GuestAccessTokens.Query(r.GuestAccessToken)}' style='display:inline-block; padding:10px 24px; background:{brand.Primary}; color:{brand.Ink}; text-decoration:none; border-radius:8px; font-size:13px; font-weight:600;'>
        📄 {r.Room.Name} PDF
    </a>
</div>"));
        }

        return $@"
{EmailHeader(dir, brand)}
<div style='text-align:center; margin-bottom:30px;'>
    <div style='font-size:48px;'>🏨</div>
    <h1 style='color:{brand.Title}; margin:10px 0 5px; font-size:22px;'>{titleText}</h1>
    <p style='color:#666; font-size:14px; margin:0;'>{messageText}</p>
</div>

<div style='background:#f8f9fa; border-radius:12px; padding:20px; margin-bottom:20px;'>
    <table style='width:100%; border-collapse:collapse;' dir='{dir}'>
        {DetailRow(GetT(t, "email.field.guest", "Misafir"), primary.GuestName, align)}
        {DetailRow(GetT(t, "email.field.guest_count", "Toplam Kişi"), totalGuests.ToString(), align)}
        {DetailRow(GetT(t, "email.field.checkin", "Giriş"), primary.CheckInDate.ToString("dd MMMM yyyy, dddd"), align)}
        {DetailRow(GetT(t, "email.field.checkout", "Çıkış"), primary.CheckOutDate.ToString("dd MMMM yyyy, dddd"), align)}
        {DetailRow(GetT(t, "email.field.nights", "Gece Sayısı"), primary.NightCount.ToString(), align)}
        {roomRows}
        {DetailRow(GetT(t, "email.field.total", "Toplam Tutar"), $"₺{MoneyFormat.Display(totalPrice)}", align, true, brand.Title)}
        {TaxRows(tax, t, align)}
    </table>
</div>

{(string.IsNullOrEmpty(paymentTimeoutNote) ? "" : $@"
<div style='background:#fff3cd; border-radius:8px; padding:14px; text-align:center; font-size:13px; color:#856404; margin-bottom:20px;'>
    ⏰ {paymentTimeoutNote}
</div>")}

{onlinePayButton}
{pdfButtons}

{BuildTrackingLinkBlock(primary, t, settings)}

<div style='background:#e8f5e9; border-radius:8px; padding:14px; text-align:center; font-size:13px; color:#2e7d32;'>
    ℹ️ {GroupStayInfoLine(t, settings, reservations)}
</div>

{EmailFooter(t, settings, brand: brand)}";
    }

    /// <summary>
    /// Grup e-postasında oda başına kısa koşul (fiyat testi H2, 24.11.2026): odaların dondurulmuş koşulu farklıysa
    /// (ör. biri Standart, biri iade edilmez) her oda için "… tarihine kadar ücretsiz iptal · ön ödeme ₺X" ya da
    /// "İade edilmez · ön ödeme ₺X"; koşullar aynıysa ya da oda kaydında koşul yoksa null (eski görünüm).
    /// </summary>
    public static IReadOnlyList<string?> GroupTermsLines(IReadOnlyList<Reservation> reservations, Dictionary<string, string> t, string lang, DateTime today)
    {
        var terms = reservations.Select(r => new RoomPolicySummary.Terms(r.NonRefundable, r.FreeCancellationUntil, r.PrepaymentAmount, r.CancellationPolicyText)).ToList();
        if (!RoomPolicySummary.Differ(terms)) return terms.Select(_ => (string?)null).ToList();
        return terms.Select(x => RoomPolicySummary.Recorded(x)
            ? RoomPolicySummary.Short(x, key => t.TryGetValue(key, out var v) ? v : null, lang, today)
            : null).ToList();
    }

    /// <summary>Grup e-postasının bilgi satırı: koşullar odaya göre farklıysa ilk odanın ücretsiz iptal tarihi yazılmaz.</summary>
    public static string GroupStayInfoLine(Dictionary<string, string> t, IReadOnlyDictionary<string, string?> settings, IReadOnlyList<Reservation> reservations)
    {
        var terms = reservations.Select(r => new RoomPolicySummary.Terms(r.NonRefundable, r.FreeCancellationUntil, r.PrepaymentAmount, r.CancellationPolicyText)).ToList();
        return RoomPolicySummary.Differ(terms)
            ? StayInfoLine(t, settings, new Reservation())
            : StayInfoLine(t, settings, reservations[0]);
    }

    private string BuildGroupReservationAdminEmail(
        List<Reservation> reservations, decimal totalPrice, int totalGuests,
        Dictionary<string, string> t, Dictionary<string, string?> settings, bool isUpdate, LookupNames payments)
    {
        var primary = reservations.First();
        var baseUrl = SiteBase(settings);

        var roomRows = string.Join("", reservations.Select(r => $@"
        {DetailRow("Oda", $"{r.Room.Name} ({r.Room.RoomCode}) — {r.GuestCount} yetişkin, {r.ChildCount} çocuk", "left")}
        {PlanRowsTurkish(r)}
        {DetailRow("Tutar", $"₺{MoneyFormat.Display(r.TotalPrice)}", "left")}
        {DetailRow("Panel", baseUrl == null ? $"#{r.Id}" : $"<a href='{baseUrl}/Admin/ReservationManagement/Detail/{r.Id}'>#{r.Id} Görüntüle</a>", "left")}
    "));

        return $@"
{EmailHeader("ltr", StaffBrand(settings))}
<div style='text-align:center; margin-bottom:25px;'>
    <div style='font-size:40px;'>🔔</div>
    <h1 style='color:#1B2A4A; margin:10px 0 5px; font-size:20px;'>Yeni Grup Rezervasyon</h1>
    <p style='color:#666; font-size:13px;'>Web sitesinden çoklu oda rezervasyonu alındı.</p>
</div>

<div style='background:#f8f9fa; border-radius:12px; padding:20px; margin-bottom:20px;'>
    <table style='width:100%; border-collapse:collapse;'>
        {DetailRow("Misafir", primary.GuestName, "left")}
        {DetailRow("Telefon", primary.GuestPhone ?? "-", "left")}
        {DetailRow("E-posta", primary.GuestEmail ?? "-", "left")}
        {DetailRow("Toplam Kişi", totalGuests.ToString(), "left")}
        {DetailRow("Giriş", primary.CheckInDate.ToString("dd.MM.yyyy"), "left")}
        {DetailRow("Çıkış", primary.CheckOutDate.ToString("dd.MM.yyyy"), "left")}
        {DetailRow("Gece", primary.NightCount.ToString(), "left")}
        {DetailRow("Ödeme Yöntemi", payments[primary.PaymentMethod], "left")}
        {DetailRow("Toplam Tutar", $"₺{MoneyFormat.Display(totalPrice)}", "left", true)}
    </table>
</div>

<div style='background:#f8f9fa; border-radius:12px; padding:20px; margin-bottom:20px;'>
    <h3 style='margin:0 0 12px; font-size:14px; color:#333;'>Oda Detayları</h3>
    <table style='width:100%; border-collapse:collapse;'>
        {roomRows}
    </table>
</div>

{EmailFooter(t, settings, includeContactInfo: false)}";
    }


    // ===================================================================
    // HELPERS
    // ===================================================================

    // Misafir e-postalarına rezervasyon takip bağlantısı (Heritage): misafir üyeliksiz durum/ödeme/iade bilgisini görür,
    // gerekirse iptal talebi bırakır. SaaS: Heritage'daki GUID takip kodu yerine misafir erişim belirteci (?t=).
    private string BuildTrackingLinkBlock(Reservation res, Dictionary<string, string> t, Dictionary<string, string?> settings)
    {
        if (string.IsNullOrEmpty(res.GuestAccessToken) || SiteBase(settings) is not { } baseUrl) return "";

        var trackUrl = $"{baseUrl}/Reservation/Track{GuestAccessTokens.Query(res.GuestAccessToken)}";

        return $@"
<div style='text-align:center; margin-bottom:20px;'>
    <a href='{trackUrl}' style='display:inline-block; padding:12px 28px; background:#475569; color:#ffffff; text-decoration:none; border-radius:8px; font-size:14px; font-weight:600;'>
        🔎 {GetT(t, "email.track_button", "Rezervasyonumu Takip Et")}
    </a>
</div>";
    }

    // ===================================================================
    // MARKA (docs/THEME_REDESIGN.md §5): misafir e-postası otelin ana rengini, otomatik yazı rengini ve logosunu
    // kullanır; personel e-postaları nötr panel rengindedir. Font e-postada güvenli yığında kalır (Arial/Helvetica);
    // uyarı kutularının sarı/kırmızı/yeşil renkleri anlamsal olduğundan sabittir.
    // ===================================================================

    internal sealed record MailBrand(string Name, string? LogoUrl, string Primary, string Ink, string Title);

    internal const string StaffPrimary = "#1B2A4A";
    private const string DefaultBrandName = "Hotel Management";

    private string BrandName(IReadOnlyDictionary<string, string?> settings)
    {
        var tenant = _services.GetService<ITenantContext>();
        var name = SiteBranding.Name(settings, tenant is { IsResolved: true } ? tenant.Tenant.Name : null);
        return string.IsNullOrWhiteSpace(name) ? DefaultBrandName : name;
    }

    // Logo e-postada mutlak adresle basılır; yol göreliyse site adresine eklenir (adres girilmemişse logo yok).
    private static string? AbsoluteLogoUrl(IReadOnlyDictionary<string, string?> settings)
    {
        var logo = settings.GetValueOrDefault("logo_url")?.Trim();
        if (string.IsNullOrEmpty(logo)) return null;
        // "/uploads/..." Linux'ta file:// mutlak adresi olarak da okunur; önce göreli yol ayrılır.
        if (!logo.StartsWith('/'))
            return Uri.TryCreate(logo, UriKind.Absolute, out var abs) && (abs.Scheme == Uri.UriSchemeHttp || abs.Scheme == Uri.UriSchemeHttps)
                ? abs.ToString() : null;
        var baseUrl = SiteBase(settings);
        if (baseUrl == null || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var site)
            || (site.Scheme != Uri.UriSchemeHttp && site.Scheme != Uri.UriSchemeHttps))
            return null;
        return baseUrl + logo;
    }

    internal MailBrand GuestBrand(IReadOnlyDictionary<string, string?> settings)
    {
        var theme = ThemeSettings.Resolve(settings);
        // Başlık beyaz kartta büyük metin: ana renk 3:1'i geçmiyorsa aynı tonun koyusu.
        return new MailBrand(BrandName(settings), AbsoluteLogoUrl(settings), theme.Light.Primary, theme.PrimaryInk,
            ThemeContrast.Suggest(theme.Light.Primary, ThemeContrast.White, 3.0));
    }

    internal MailBrand StaffBrand(IReadOnlyDictionary<string, string?> settings) => StaffBrand(BrandName(settings));

    // Personel e-postalarının nötr görünümü; diğer yönetici bildirimleri (ör. Channex kesintisi) de bunu kullanır.
    internal static MailBrand StaffBrand(string name) => new(name, null, StaffPrimary, ThemeContrast.White, StaffPrimary);

    internal static string EmailHeader(string dir, MailBrand brand)
    {
        var name = System.Net.WebUtility.HtmlEncode(brand.Name);
        var mark = brand.LogoUrl is { } logo
            ? $"<img src='{System.Net.WebUtility.HtmlEncode(logo)}' alt='{name}' style='max-height:48px; max-width:220px; height:auto; border:0;'>"
            : $"<span style='color:{brand.Ink}; font-size:22px; font-weight:700; letter-spacing:1px;'>{name}</span>";
        return $@"
<!DOCTYPE html>
<html dir='{dir}'>
<head><meta charset='utf-8'></head>
<body style='margin:0; padding:0; background:#f0f0f0; font-family:Arial,Helvetica,sans-serif;'>
<div style='max-width:560px; margin:20px auto; background:#ffffff; border-radius:16px; overflow:hidden; box-shadow:0 2px 12px rgba(0,0,0,0.08);'>
    <div style='background:{brand.Primary}; padding:18px 30px; text-align:center;'>
        {mark}
    </div>
    <div style='padding:30px;'>";
    }

    internal static string EmailFooter(Dictionary<string, string> t, Dictionary<string, string?> settings, bool includeContactInfo = true,
        MailBrand? brand = null)
    {
        var brandName = System.Net.WebUtility.HtmlEncode(brand?.Name ?? DefaultBrandName);
        if (!includeContactInfo)
        {
            return $@"
    </div>
    <div style='background:#f8f9fa; padding:20px 30px; text-align:center; border-top:1px solid #eee;'>
        <p style='margin:0; font-size:11px; color:#bbb;'>© {DateTime.Now.Year} {brandName}. {GetT(t, "footer.rights", "Tüm hakları saklıdır.")}</p>
    </div>
</div>
</body>
</html>";
        }

        var address = settings.GetValueOrDefault("contact_address") ?? "İzmir, Türkiye";
        var phone = settings.GetValueOrDefault("contact_phone") ?? "+90 (5XX) XXX XX XX";
        var email = settings.GetValueOrDefault("contact_email") ?? "info@ivahotel.com";
        var instagram = settings.GetValueOrDefault("instagram_url");

        var instagramLine = string.IsNullOrEmpty(instagram) ? "" : $@"
        <p style='margin:0 0 5px; font-size:12px; color:#999;'>
            <a href='{instagram}' style='color:#999; text-decoration:none;'>📷 Instagram</a>
        </p>";

        return $@"
    </div>
    <div style='background:#f8f9fa; padding:20px 30px; text-align:center; border-top:1px solid #eee;'>
     <p style='margin:0 0 5px; font-size:12px; color:#999;'>{brandName} — {address}</p>
        <p style='margin:0 0 5px; font-size:12px; color:#999;'>📞 {phone} &nbsp;|&nbsp; ✉️ {email}</p>
        {instagramLine}
       <p style='margin:0; font-size:11px; color:#bbb;'>© {DateTime.Now.Year} {brandName}. {GetT(t, "footer.rights", "Tüm hakları saklıdır.")}</p>
    </div>
</div>
</body>
</html>";
    }

    // Ödeme süresi uyarısının yanında ödenecek hesap; değerler otelin girdiği serbest metindir.
    public static string BankDetailsHtml(IReadOnlyDictionary<string, string?> settings, Dictionary<string, string> t)
    {
        var iban = settings.GetValueOrDefault("payment_bank_iban");
        if (string.IsNullOrWhiteSpace(iban)) return "";
        var parts = new List<string>();
        if (settings.GetValueOrDefault("payment_bank_name") is { Length: > 0 } bank)
            parts.Add($"{GetT(t, "payment.bank_name", "Banka")}: {bank}");
        if (settings.GetValueOrDefault("payment_bank_account_holder") is { Length: > 0 } holder)
            parts.Add($"{GetT(t, "payment.account_holder", "Hesap Sahibi")}: {holder}");
        parts.Add($"IBAN: {iban}");
        return "<br/>" + string.Join("<br/>", parts.Select(System.Net.WebUtility.HtmlEncode));
    }

    /// <summary>
    /// Fiyat seçeneği ve pansiyon satırları (docs/RATE_PLAN_BOARD_TYPES.md §7). Plan adı rezervasyona varsayılan dilde
    /// dondurulduğu için yalnız varsayılan dildeki e-postada basılır; pansiyon dondurulan koddan misafirin dilinde yazılır.
    /// </summary>
    private static string PlanRows(Reservation res, Dictionary<string, string> t, string align, bool showPlanName)
    {
        var rows = "";
        if (showPlanName && !string.IsNullOrWhiteSpace(res.RatePlanName))
            rows += DetailRow(GetT(t, "rateplan.label", "Fiyat seçeneği"), System.Net.WebUtility.HtmlEncode(res.RatePlanName), align);
        var board = BoardTypes.Describe(res.BoardType, res.BreakfastIncluded, key => GetT(t, key, TurkishBoardText(key)));
        if (board != null)
            rows += DetailRow(GetT(t, "board.label", "Pansiyon"), System.Net.WebUtility.HtmlEncode(board), align);
        return rows;
    }

    private static string PlanRowsTurkish(Reservation res)
    {
        var rows = "";
        if (!string.IsNullOrWhiteSpace(res.RatePlanName))
            rows += DetailRow("Fiyat planı", System.Net.WebUtility.HtmlEncode(res.RatePlanName), "left");
        if (BoardTypes.DescribeTurkish(res.BoardType, res.BreakfastIncluded) is { } board)
            rows += DetailRow("Pansiyon", System.Net.WebUtility.HtmlEncode(board), "left");
        return rows;
    }

    // Çeviri tablosunda anahtar yoksa Türkçe pansiyon metni.
    private static string TurkishBoardText(string key)
    {
        if (key == "board.legacy_breakfast") return "Kahvaltı dahil";
        foreach (var b in BoardTypes.All)
        {
            if (key == BoardTypes.NameKey(b)) return BoardTypes.TurkishName(b);
            if (key == BoardTypes.DescriptionKey(b)) return BoardTypes.TurkishDescription(b);
        }
        return key;
    }

    private static async Task<bool> IsDefaultLangAsync(ILanguageService languageService, string lang) =>
        string.Equals((await languageService.GetDefaultLanguageAsync())?.Code ?? "tr", lang, StringComparison.OrdinalIgnoreCase);

    internal static string DetailRow(string label, string value, string align, bool highlight = false, string highlightColor = StaffPrimary)
    {
        var valueStyle = highlight
            ? $"font-size:16px; font-weight:700; color:{highlightColor};"
            : "font-size:14px; font-weight:500; color:#333;";

        return $@"
<tr>
    <td style='padding:8px 0; font-size:13px; color:#888; text-align:{align}; width:40%; border-bottom:1px solid #f0f0f0;'>{label}</td>
    <td style='padding:8px 0; {valueStyle} text-align:{(align == "right" ? "left" : "right")}; border-bottom:1px solid #f0f0f0;'>{value}</td>
</tr>";
    }

    // Vergi dökümü satırları (Heritage TaxPolicy) — rezervasyonda dondurulan oranlarla; döküm yoksa boş.
    // Satırlar Web'deki TaxLines ile aynı kurala uyar (oranı 0 olan vergi, tutarı 0 olan ek hizmet basılmaz).
    private static string TaxRows(TaxBreakdown? b, Dictionary<string, string> t, string align)
    {
        if (b == null) return "";
        var sb = new System.Text.StringBuilder();
        sb.Append(DetailRow(GetT(t, "tax.title", "Vergi dökümü"), "", align));
        sb.Append(DetailRow(GetT(t, "tax.net", "Konaklama bedeli (vergiler hariç)"), $"₺{MoneyFormat.N2(b.Net)}", align));
        if (b.VatRate > 0)
            sb.Append(DetailRow(string.Format(GetT(t, "tax.vat", "KDV (%{0})"), TaxPolicy.FormatRate(b.VatRate)), $"₺{MoneyFormat.N2(b.Vat)}", align));
        if (b.AccommodationRate > 0)
            sb.Append(DetailRow(string.Format(GetT(t, "tax.accommodation_tax", "Konaklama vergisi (%{0})"), TaxPolicy.FormatRate(b.AccommodationRate)), $"₺{MoneyFormat.N2(b.AccommodationTax)}", align));
        if (b.Extras > 0)
            sb.Append(DetailRow(GetT(t, "tax.extras", "Ek hizmetler (vergiler dahil)"), $"₺{MoneyFormat.N2(b.Extras)}", align));
        return sb.ToString();
    }

    // Ürün kararı 04.11.2026 (B4): ön ödemenin altında kısmi ödeme alınmış beklemedeki rezervasyon süre aşımıyla iptal
    // edilmez; "X saat içinde ödeyin" yerine ödenen tutar ve kalan ön ödeme yazılır. Ön ödeme karşılanmışsa null.
    private static string? DepositShortfallNote(IReadOnlyCollection<Reservation> rooms, Dictionary<string, string> t)
    {
        var paid = rooms.Sum(r => r.PaidAmount);
        var shortfall = PrepaymentDeposit.Shortfall(rooms
            .Select(r => new PrepaymentDeposit.Row(r.Status == ReservationStatus.Pending, r.PaidAmount, r.TotalPrice, r.PrepaymentAmount))
            .ToList());
        if (paid <= 0 || shortfall <= 0) return null;
        return string.Format(GetT(t, "confirmation.deposit_shortfall_note",
                "Ödemeniz alındı: {0}. Rezervasyonunuzun kesinleşmesi için kalan ön ödeme: {1}."),
            $"₺{MoneyFormat.N2(paid)}", $"₺{MoneyFormat.N2(shortfall)}");
    }

    /// <summary>
    /// Onaylı rezervasyonun misafir metni. "Ödemeniz alındı" yalnız gerçekten ödeme kaydı varsa yazılır; panelden
    /// açılan (Confirmed, ödeme 0) rezervasyonda misafire ödeme alınmış gibi görünmesin.
    /// </summary>
    private static string ConfirmedMessage(Dictionary<string, string> t, decimal paidAmount) => paidAmount > 0
        ? GetT(t, "email.new_reservation.message_confirmed", "Ödemeniz alındı, sizi ağırlamaktan mutluluk duyacağız.")
        : GetT(t, "email.new_reservation.message_confirmed_unpaid", "Rezervasyonunuz onaylandı, sizi ağırlamaktan mutluluk duyacağız.");

    private static string GetT(Dictionary<string, string> t, string key, string fallback)
    {
        return t.TryGetValue(key, out var value) && !string.IsNullOrEmpty(value) ? value : fallback;
    }

    /// <summary>
    /// W-03: misafir e-postasının bilgi satırı otelin ayarlarından üretilir (eskiden sabit "14:00 / 12:00 / 48 saat" yazıyordu).
    /// Giriş/çıkış saati StayPolicy'den; ücretsiz iptal tarihi rezervasyona yazılmış koşuldan (süre geçtiyse ya da iade
    /// edilmez fiyatsa satır eklenmez).
    /// </summary>
    public static string StayInfoLine(Dictionary<string, string> t, IReadOnlyDictionary<string, string?> settings, Reservation reservation)
    {
        var stay = StayPolicy.FromSettings(settings);
        var line = SafeFormat(GetT(t, "email.stay_times", "Giriş saati {0}, çıkış saati {1}."),
            "Giriş saati {0}, çıkış saati {1}.", stay.CheckInText, stay.CheckOutText);
        if (reservation.FreeCancellationUntil is { } until && until.Date >= DateTime.Today)
            line += " " + SafeFormat(GetT(t, "email.free_cancellation_until", "Ücretsiz iptal: {0} tarihine kadar."),
                "Ücretsiz iptal: {0} tarihine kadar.", until.ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture));
        return line;
    }

    private static string SafeFormat(string template, string fallback, params object[] args)
    {
        try { return string.Format(template, args); }
        catch (FormatException) { return string.Format(fallback, args); }
    }

    private static string FormatGuestCounts(Reservation reservation, Dictionary<string, string> translations)
    {
        var adults = GetT(translations, "reservation.adult_count", "yetişkin");
        var children = GetT(translations, "reservation.child_count", "çocuk");
        return $"{adults}: {reservation.GuestCount}, {children}: {reservation.ChildCount}";
    }


    private async Task<bool> EmailEnabledAsync(IEmailService email)
    {
        var enabled = await email.IsEnabledAsync();
        if (enabled || !_services.GetRequiredService<NotificationDeliveryContext>().IsOutboxDelivery)
            return enabled;

        // SMTP'si kapalı ya da hiç ayarlanmamış otelde yeniden denemenin anlamı yok: kayıt tamamlanır.
        // Otel e-posta istiyor ama ayar kullanılamıyorsa (ör. parola çözülemiyor) gerçek arızadır: yeniden denenir.
        var settings = await _services.GetRequiredService<IMailConfigurationService>().GetSettingsAsync();
        if (settings.IsEnabled && !string.IsNullOrWhiteSpace(settings.Host))
            throw new InvalidOperationException("Notification transport unavailable.");
        return false;
    }

    private async Task SendEmailAsync(IEmailService email, string address, string name, string subject, string html)
    {
        var result = await email.SendEmailAsync(address, name, subject, html);
        if (!result.Success && _services.GetRequiredService<NotificationDeliveryContext>().IsOutboxDelivery)
            throw new InvalidOperationException("Notification delivery failed.");
    }
    /// <summary>Geçerli bir dil kodu döndürür. guestLang geçerliyse onu, değilse varsayılanı kullanır.</summary>
    private static async Task<string> ResolveLangAsync(ILanguageService languageService, string? guestLang)
    {
        if (!string.IsNullOrEmpty(guestLang))
        {
            var lang = await languageService.GetLanguageByCodeAsync(guestLang);
            if (lang != null && lang.IsActive)
                return lang.Code;
        }

        var defaultLang = await languageService.GetDefaultLanguageAsync();
        return defaultLang?.Code ?? "tr";
    }

    private static async Task<bool> IsRtlAsync(ILanguageService languageService, string langCode)
    {
        var lang = await languageService.GetLanguageByCodeAsync(langCode);
        return lang?.IsRtl ?? false;
    }
}
