using System.Security.Claims;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Core.Helpers;
using System.Net.Mail;

namespace IVA.HotelManagement.Web.Controllers.Admin;

[Authorize]
[Route("Admin/[controller]")]
public class SiteSettingsController : Controller
{
    private readonly ISiteSettingService _settingService;
    private readonly IFileUploadService _fileService;
    private readonly IRoomService _roomService;
    private readonly IMailConfigurationService _mailConfiguration;
    private readonly IEmailService _emailService;

    public SiteSettingsController(
        ISiteSettingService settingService,
        IFileUploadService fileService,
        IRoomService roomService,
        IMailConfigurationService mailConfiguration,
        IEmailService emailService)
    {
        _settingService = settingService;
        _fileService = fileService;
        _roomService = roomService;
        _mailConfiguration = mailConfiguration;
        _emailService = emailService;
    }

    // Kayıttan sonra bölümün kendi adresine dönülür (07.11.2026). Sıra: formun returnTab değeri (iç anahtar, eski sekme adı
    // ya da adres parçası), sonra POST adresindeki bölüm (/Admin/{Bölüm}/Update…), ikisi de yoksa ilk bölüm.
    private IActionResult RedirectToIndexWithTab(string? returnTab)
    {
        var section = AdminMenu.FindSettingsSection(returnTab)
            ?? AdminMenu.FindSettingsSection(RouteData?.Values["section"] as string)
            ?? AdminMenu.SettingsSections[0];
        return Redirect(section.Url);
    }

    // Heritage (01.10.2026): Ödeme sekmesindeki formlar sayfa yenilenmeden (fetch, X-Requested-With) gönderilir ve
    // sekmenin güncel durumunu JSON olarak alır. SaaS: kartla ödeme platform modülüdür, durum yalnız açık/kapalı.
    private bool IsAjaxRequest()
        => AjaxRequest.IsLegacyAjax(Request);

    private async Task<bool> OnlinePaymentAvailableAsync() =>
        HttpContext?.RequestServices?.GetService<IOnlinePaymentAvailability>() is { } onlinePayment
        && await onlinePayment.IsAvailableAsync();

    private async Task<IActionResult> PaymentResultAsync(string? returnTab, string level, string message)
    {
        if (IsAjaxRequest())
        {
            var settings = await _settingService.GetAllAsync();
            // Sayfanın ilk çizimindeki JSON ile aynı biçim (camelCase): JS iki kaynağı aynı okur.
            var payment = System.Text.Json.JsonSerializer.SerializeToElement(await PaymentStateAsync(settings), PaymentMethodsState.JsonOptions);
            return Json(new { ok = level != "error", level, message, payment });
        }

        TempData[level == "success" ? "SuccessMessage" : "ErrorMessage"] = message;
        return RedirectToIndexWithTab(returnTab);
    }

    // POS durumu (anahtar içermez): yalnız paket yetkisi varsa okunur.
    private async Task<IVA.HotelManagement.Web.Services.TenantPaymentStatus?> PaymentProviderStatusAsync(IReadOnlyDictionary<string, string?> settings)
    {
        if (settings.GetValueOrDefault("payment_online_enabled") != "true") return null;
        var tenant = HttpContext?.RequestServices?.GetService<ITenantContext>();
        if (tenant?.IsResolved != true
            || HttpContext!.RequestServices.GetService<IVA.HotelManagement.Web.Services.TenantPaymentCredentialService>() is not { } credentials)
            return null;
        return await credentials.GetStatusAsync(tenant.Tenant.Id, HttpContext.RequestAborted);
    }

    private async Task<PaymentMethodsState> PaymentStateAsync(IReadOnlyDictionary<string, string?> settings,
        IVA.HotelManagement.Web.Services.TenantPaymentStatus? status = null)
    {
        status ??= await PaymentProviderStatusAsync(settings);
        return PaymentMethodsState.From(settings, await OnlinePaymentAvailableAsync(), status?.Paused == true);
    }

    [HttpPost("UpdateChildPolicy")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateChildPolicy")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateChildPolicy(string?[]? bandMaxAge, string?[]? bandKind,
        string?[]? bandAmount, string? returnTab, int? maximumChildCount = null)
    {
        var bands = new List<ChildBand>();
        var ages = bandMaxAge ?? [];
        for (var i = 0; i < ages.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(ages[i])) continue;
            if (!int.TryParse(ages[i], out var maxAge))
            {
                TempData["ErrorMessage"] = "Bant üst yaşı tam sayı olmalıdır.";
                return RedirectToIndexWithTab(returnTab);
            }
            var rawKind = i < (bandKind?.Length ?? 0) ? bandKind![i] : null;
            var kind = rawKind?.Trim().ToLowerInvariant() switch
            {
                "percent" => ChildFeeKind.Percent,
                "fixed" => ChildFeeKind.Fixed,
                _ => ChildFeeKind.Free
            };
            decimal amount = 0;
            if (kind != ChildFeeKind.Free)
            {
                var rawAmount = i < (bandAmount?.Length ?? 0) ? bandAmount![i] : null;
                if (!decimal.TryParse(rawAmount?.Trim().Replace(',', '.'),
                    System.Globalization.NumberStyles.AllowDecimalPoint,
                    System.Globalization.CultureInfo.InvariantCulture, out amount))
                {
                    TempData["ErrorMessage"] = $"{i + 1}. bant için ücret girin.";
                    return RedirectToIndexWithTab(returnTab);
                }
            }
            bands.Add(new ChildBand(maxAge, kind, amount));
        }
        var (policy, error) = ChildPolicy.Create(bands);
        if (policy == null)
        {
            TempData["ErrorMessage"] = error;
            return RedirectToIndexWithTab(returnTab);
        }
        await _settingService.SetValueAsync(ChildPolicy.BandsKey, policy.Serialize());
        // SaaS eki: rezervasyon formlarındaki azami çocuk sayısı (Heritage'da yok) çocuk politikası kartında düzenlenir.
        if (maximumChildCount is { } maxChildren)
            await _settingService.SetValueAsync("maximum_child_count", Math.Clamp(maxChildren, 0, 8).ToString());
        TempData["SuccessMessage"] = "Çocuk politikası kaydedildi.";
        return RedirectToIndexWithTab(returnTab);
    }

    /// <summary>
    /// Eski tek adres (07.11.2026 öncesi): <c>/Admin/SiteSettings</c> ve <c>?tab=</c> değerlerinin hepsi (genel, moduller,
    /// yasal dahil) bölümün kendi adresine kalıcı yönlenir; bilinmeyen değer ilk bölüme gider. İzin hedef ekranda denetlenir.
    /// </summary>
    [HttpGet("")]
    [RequirePermission("settings.view")] // Same gate as the old settings page it replaces.
    public IActionResult LegacyIndex(string? tab = null, string? returnTab = null)
        => RedirectPermanent(AdminMenu.ResolveSettingsSection(string.IsNullOrWhiteSpace(tab) ? returnTab : tab).Url);

    /// <summary>
    /// Kaldırılan Tesis Kimliği ekranı (16.11.2026): otel adı, işletme adı ve türü Ana Sayfa ve Marka ekranındaki
    /// "Otel Adı ve Tanıtım" kartına taşındı; eski adres (yer imleri, eski e-postalar) oraya kalıcı yönlenir.
    /// </summary>
    [HttpGet("/Admin/PropertyIdentity")]
    [RequirePermission("settings.view")]
    public IActionResult LegacyPropertyIdentity() => RedirectPermanent(AdminMenu.LegacyPropertyIdentityUrl);

    /// <summary>Bölüm ekranı: <c>/Admin/Branding</c>, <c>/Admin/PaymentMethods</c> … (AdminMenu.SettingsSections).</summary>
    [HttpGet(AdminMenu.SettingsRoute)]
    [RequirePermission("settings.view")]
    public async Task<IActionResult> Index(string? section = null)
    {
        ViewBag.SettingsSection = AdminMenu.ResolveSettingsSection(section);

        var settings = await _settingService.GetAllAsync();
        var rooms = await _roomService.GetAllRoomsAsync();

        ViewBag.Rooms = rooms
            .Where(r => r.IsActive)
            .OrderBy(r => r.RoomCode)
            .ToList();
        // Never pass the protected storage value or decrypted password to any view.
        foreach (var key in settings.Keys.Where(k => k.StartsWith("smtp_", StringComparison.OrdinalIgnoreCase)).ToArray())
            settings.Remove(key);
        ViewBag.CanManageSmtp = SmtpAdministratorAttribute.CanManage(User);
        if (SmtpAdministratorAttribute.CanManage(User))
        {
            var mail = await _mailConfiguration.GetSettingsAsync();
            ViewBag.HasMailPassword = !string.IsNullOrEmpty(mail.Password);
            mail.Password = string.Empty;
            ViewBag.MailSettings = mail;
        }
        ViewBag.SiteLanguageOptions = await SiteLanguageOptionsAsync(settings.GetValueOrDefault(SiteLanguages.SettingKey));
        ViewBag.Kbs = KbsStore is { } kbs ? await kbs.GetAsync() : new KbsSettings();
        // Pasaport okuma: anahtarı platform girer; otel yalnız hazır olup olmadığını görür (docs/PASSPORT_OCR_VISION.md).
        if (settings.GetValueOrDefault(ModuleKeys.SettingKeys[ModuleKeys.PassportOcr]) == "true"
            && HttpContext?.RequestServices?.GetService(typeof(IPassportOcrService)) is IPassportOcrService ocr)
            ViewBag.OcrReady = await ocr.IsConfiguredAsync(HttpContext.RequestAborted);
        // Döviz gösterimi kartı: platform bu otelin anahtarını girdiyse kurlar otomatik (anahtarın kendisi otele gelmez).
        ViewBag.ExchangeRatesManaged = HttpContext?.RequestServices?.GetService<ITenantExchangeRateKey>() is { } fx
            && await fx.HasKeyAsync(HttpContext.RequestAborted);
        // Eski otel bazlı (düz metin) döviz anahtarı görünüme hiç gitmez.
        settings.Remove(IVA.HotelManagement.Core.Helpers.ExchangeRateApiKey.LegacyTenantSettingKey);
        // Ödeme Yöntemleri (16.11.2026): POS bilgilerini yalnız platform girer. Panelde durum (anahtarsız) görünür; kartla
        // ödemeyi yalnız otel sahibi şifresiyle duraklatır / yeniden açar.
        if (((AdminMenu.SettingsSection)ViewBag.SettingsSection).Tab == "odeme")
        {
            var paymentStatus = await PaymentProviderStatusAsync(settings);
            ViewBag.PaymentProviderStatus = paymentStatus;
            ViewBag.PaymentState = await PaymentStateAsync(settings, paymentStatus);
            ViewBag.IsTenantOwner = IsTenantOwner(out _);
            ViewBag.SupportEmail = HttpContext?.RequestServices?.GetService<Microsoft.Extensions.Configuration.IConfiguration>()?["Platform:SupportEmail"];
        }

        return View("~/Views/Admin/SiteSettings/Index.cshtml", settings);
    }

    [HttpPost("UploadBrandImage")]
    [HttpPost(AdminMenu.SettingsRoute + "/UploadBrandImage")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(UploadLimits.SingleImageRequestBytes)]
    public async Task<IActionResult> UploadBrandImage(IFormFile photo, string imageType, string? returnTab)
    {
        var isLogo = string.Equals(imageType, "logo", StringComparison.OrdinalIgnoreCase);
        var isFavicon = string.Equals(imageType, "favicon", StringComparison.OrdinalIgnoreCase);
        if (!isLogo && !isFavicon)
            return BadRequest();

        var label = isLogo ? "Logo" : "Favicon";
        if (photo == null || photo.Length == 0)
        {
            TempData["ErrorMessage"] = $"Lütfen bir {label.ToLowerInvariant()} dosyası seçin.";
            return RedirectToIndexWithTab(returnTab);
        }

        if (!_fileService.IsValidImage(photo.FileName, photo.Length))
        {
            TempData["ErrorMessage"] = "Geçersiz dosya. (JPG, PNG, WEBP - max 10 MB)";
            return RedirectToIndexWithTab(returnTab);
        }

        var settingKey = isLogo ? "logo_url" : "favicon_url";
        var oldPath = await _settingService.GetValueAsync(settingKey);

        string filePath;
        using (var stream = photo.OpenReadStream())
        {
            try { (_, filePath, _) = await _fileService.UploadImageAsync(stream, photo.FileName, "brand"); }
            catch (ArgumentException ex)
            {
                TempData["ErrorMessage"] = FileUploadService.RejectionMessage(ex);
                return RedirectToIndexWithTab(returnTab);
            }
        }
        await _settingService.SetValueAsync(settingKey, filePath);

        if (!string.IsNullOrWhiteSpace(oldPath) && oldPath.StartsWith("/uploads/", StringComparison.OrdinalIgnoreCase))
            _fileService.DeleteImage(oldPath);

        TempData["SuccessMessage"] = $"{label} güncellendi.";
        return RedirectToIndexWithTab(returnTab);
    }

    [HttpPost("DeleteBrandImage")]
    [HttpPost(AdminMenu.SettingsRoute + "/DeleteBrandImage")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteBrandImage(string imageType, string? returnTab)
    {
        var isLogo = string.Equals(imageType, "logo", StringComparison.OrdinalIgnoreCase);
        var isFavicon = string.Equals(imageType, "favicon", StringComparison.OrdinalIgnoreCase);
        if (!isLogo && !isFavicon)
            return BadRequest();

        var settingKey = isLogo ? "logo_url" : "favicon_url";
        var oldPath = await _settingService.GetValueAsync(settingKey);
        if (!string.IsNullOrWhiteSpace(oldPath) && oldPath.StartsWith("/uploads/", StringComparison.OrdinalIgnoreCase))
            _fileService.DeleteImage(oldPath);

        await _settingService.SetValueAsync(settingKey, isLogo ? null : "/favicon.ico");

        TempData["SuccessMessage"] = isLogo ? "Logo kaldırıldı." : "Favicon varsayılana döndürüldü.";
        return RedirectToIndexWithTab(returnTab);
    }

    [HttpPost("UploadAboutImage")]
    [HttpPost(AdminMenu.SettingsRoute + "/UploadAboutImage")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(UploadLimits.SingleImageRequestBytes)]
    public async Task<IActionResult> UploadAboutImage(IFormFile photo, string? returnTab)
    {
        if (photo == null || photo.Length == 0)
        {
            TempData["ErrorMessage"] = "Lütfen bir fotoğraf seçin.";
            return RedirectToIndexWithTab(returnTab);
        }

        if (!_fileService.IsValidImage(photo.FileName, photo.Length))
        {
            TempData["ErrorMessage"] = "Geçersiz dosya. (JPG, PNG, WEBP — max 10MB)";
            return RedirectToIndexWithTab(returnTab);
        }

        var oldPath = await _settingService.GetValueAsync("about_image");

        string filePath;
        using (var stream = photo.OpenReadStream())
        {
            try { (_, filePath, _) = await _fileService.UploadImageAsync(stream, photo.FileName, "site"); }
            catch (ArgumentException ex)
            {
                TempData["ErrorMessage"] = FileUploadService.RejectionMessage(ex);
                return RedirectToIndexWithTab(returnTab);
            }
        }

        await _settingService.SetValueAsync("about_image", filePath);
        if (!string.IsNullOrEmpty(oldPath))
            _fileService.DeleteImage(oldPath);

        TempData["SuccessMessage"] = "Tesis fotoğrafı güncellendi.";
        return RedirectToIndexWithTab(returnTab);
    }

    [HttpPost("UpdateHomeVideo")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateHomeVideo")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateHomeVideo(bool enabled, string? videoUrl, string? returnTab = "marka")
    {
        if (!ModelState.IsValid || !HomePromoVideo.TryParseUrl(videoUrl, out var videoId) || enabled && videoId is null)
        {
            TempData["ErrorMessage"] = "Geçerli bir YouTube video bağlantısı girin. Bölümü açmak için video bağlantısı gereklidir.";
            return RedirectToIndexWithTab(returnTab);
        }
        await _settingService.SetValueAsync(HomePromoVideo.SettingKey,
            new HomePromoVideo(enabled, videoId).Serialize());
        TempData["SuccessMessage"] = "Ana sayfa tanıtım videosu kaydedildi.";
        return RedirectToIndexWithTab(returnTab);
    }

    private async Task<List<string>> LoadHeroSlidesAsync() =>
        HeroSlides.FromSettings(await _settingService.GetAllAsync());

    private async Task SaveHeroSlidesAsync(List<string> slides)
    {
        await _settingService.SetValueAsync(HeroSlides.SettingKey, HeroSlides.Serialize(slides));
        await _settingService.SetValueAsync(HeroSlides.LegacyKey, null);
    }

    [HttpPost("UploadHeroSlides")]
    [HttpPost(AdminMenu.SettingsRoute + "/UploadHeroSlides")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(UploadLimits.MaximumRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = UploadLimits.MaximumRequestBytes)]
    public async Task<IActionResult> UploadHeroSlides(List<IFormFile>? photos, string? returnTab)
    {
        if (UploadLimits.IsBatchTooLarge(photos))
        {
            TempData["ErrorMessage"] = UploadLimits.BatchTooLargeMessage;
            return RedirectToIndexWithTab(returnTab);
        }
        var files = photos?.Where(photo => photo is { Length: > 0 }).ToList() ?? [];
        if (files.Count == 0)
        {
            TempData["ErrorMessage"] = "Lütfen en az bir fotoğraf seçin.";
            return RedirectToIndexWithTab(returnTab);
        }
        var slides = await LoadHeroSlidesAsync();
        if (slides.Count + files.Count > HeroSlides.MaxSlides)
        {
            TempData["ErrorMessage"] = $"En fazla {HeroSlides.MaxSlides} slayt eklenebilir.";
            return RedirectToIndexWithTab(returnTab);
        }
        if (files.Any(photo => !_fileService.IsValidImage(photo.FileName, photo.Length)))
        {
            TempData["ErrorMessage"] = "Geçersiz fotoğraf. JPG, PNG veya WEBP; dosya başına en fazla 10 MB.";
            return RedirectToIndexWithTab(returnTab);
        }
        var added = new List<string>();
        foreach (var photo in files)
        {
            using var stream = photo.OpenReadStream();
            try { added.Add((await _fileService.UploadImageAsync(stream, photo.FileName, "site")).FilePath); }
            catch (ArgumentException ex)
            {
                // All or nothing: the slides of this batch already written are removed again.
                foreach (var path in added) _fileService.DeleteImage(path);
                TempData["ErrorMessage"] = $"{photo.FileName}: {FileUploadService.RejectionMessage(ex)} Hiçbir slayt eklenmedi.";
                return RedirectToIndexWithTab(returnTab);
            }
        }
        slides.AddRange(added);
        await SaveHeroSlidesAsync(slides);
        TempData["SuccessMessage"] = $"{files.Count} slayt eklendi.";
        return RedirectToIndexWithTab(returnTab);
    }

    [HttpPost("DeleteHeroSlide")]
    [HttpPost(AdminMenu.SettingsRoute + "/DeleteHeroSlide")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteHeroSlide(string path, string? returnTab)
    {
        var slides = await LoadHeroSlidesAsync();
        var existing = slides.FirstOrDefault(item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            TempData["ErrorMessage"] = "Slayt bulunamadı.";
            return RedirectToIndexWithTab(returnTab);
        }
        slides.Remove(existing);
        await SaveHeroSlidesAsync(slides);
        if (IsSiteImage(existing)) _fileService.DeleteImage(existing);
        TempData["SuccessMessage"] = "Slayt silindi.";
        return RedirectToIndexWithTab(returnTab);
    }

    [HttpPost("MoveHeroSlide")]
    [HttpPost(AdminMenu.SettingsRoute + "/MoveHeroSlide")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> MoveHeroSlide(string path, int direction, string? returnTab)
    {
        var slides = await LoadHeroSlidesAsync();
        if (slides.Any(item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase)) && direction is -1 or 1)
            await SaveHeroSlidesAsync(HeroSlides.Move(slides, path, direction));
        return RedirectToIndexWithTab(returnTab);
    }

    // A cover may intentionally reuse a room photo. Removing the cover must not delete that room asset.
    private static bool IsSiteImage(string? path) => path is not null &&
        path.StartsWith("/uploads/", StringComparison.OrdinalIgnoreCase) &&
        path.Contains("/site/", StringComparison.OrdinalIgnoreCase);

    [HttpPost("UpdateHeroOverlay")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateHeroOverlay")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateHeroOverlay(string? overlayOpacity, string? returnTab)
    {
        if (decimal.TryParse(overlayOpacity?.Replace(",", "."),
            System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture, out var val))
        {
            val = Math.Clamp(val, 0m, 1m);
            await _settingService.SetValueAsync("hero_overlay_opacity",
                val.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
        }

        TempData["SuccessMessage"] = "Kapak görselinin karartma ayarı kaydedildi.";
        return RedirectToIndexWithTab(returnTab);
    }

    [HttpPost("DeleteAboutImage")]
    [HttpPost(AdminMenu.SettingsRoute + "/DeleteAboutImage")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteAboutImage(string? returnTab)
    {
        var path = await _settingService.GetValueAsync("about_image");
        if (!string.IsNullOrEmpty(path))
            _fileService.DeleteImage(path);

        await _settingService.SetValueAsync("about_image", null);

        TempData["SuccessMessage"] = "Tesis fotoğrafı silindi.";
        return RedirectToIndexWithTab(returnTab);
    }

    [HttpPost("UpdateStats")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateStats")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateStats(
        string experienceYears,
        string guestCount,
        string rating,
        string? returnTab)
    {
        await _settingService.SetValueAsync("about_experience_years", experienceYears?.Trim());
        await _settingService.SetValueAsync("about_guest_count", guestCount?.Trim());
        await _settingService.SetValueAsync("about_rating", rating?.Trim());

        TempData["SuccessMessage"] = "İstatistikler güncellendi.";
        return RedirectToIndexWithTab(returnTab);
    }

    [HttpPost("UpdateContact")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateContact")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateContact(
        string address,
        string phone,
        string email,
        string? mapUrl,
        string? instagramUrl,
        string? whatsappNumber,
        string? returnTab,
        string? hoursTr = null,
        string? hoursEn = null,
        string? hoursAr = null,
        string? directionsTr = null,
        string? directionsEn = null,
        string? directionsAr = null,
        bool mapDisabled = false)
    {
        // Harita: iframe kodu ya da embed adresi kabul edilir, yalnız doğrulanmış Google embed adresi
        // saklanır (HTML saklanmaz — depolanmış XSS ve başka siteyi gömme riski).
        if (!IVA.HotelManagement.Core.Helpers.MapEmbed.TryNormalize(mapUrl, out var mapEmbedUrl, out var mapError))
        {
            TempData["ErrorMessage"] = mapError?.Replace("iframe", "yerleştirme").Replace(" (src)", "").Replace(" (embed)", "");
            return RedirectToIndexWithTab(returnTab);
        }

        // 16.11.2026 (docs/GUEST_CONTACT_ABOUT.md §1): iletişim saatleri ve "Nasıl gelinir" metni (tr/en/ar, isteğe bağlı).
        var hours = new Dictionary<string, string?> { ["tr"] = hoursTr, ["en"] = hoursEn, ["ar"] = hoursAr };
        var directions = new Dictionary<string, string?> { ["tr"] = directionsTr, ["en"] = directionsEn, ["ar"] = directionsAr };
        if (hours.Values.Any(v => v?.Trim().Length > GuestContactInfo.HoursMaxLength) ||
            directions.Values.Any(v => v?.Trim().Length > GuestContactInfo.DirectionsMaxLength))
        {
            TempData["ErrorMessage"] = $"İletişim saatleri en çok {GuestContactInfo.HoursMaxLength}, \"Nasıl gelinir\" metni en çok " +
                                       $"{GuestContactInfo.DirectionsMaxLength} karakter olabilir.";
            return RedirectToIndexWithTab(returnTab);
        }

        await _settingService.SetValueAsync("contact_address", address?.Trim());
        await _settingService.SetValueAsync("contact_phone", phone?.Trim());
        await _settingService.SetValueAsync("contact_email", email?.Trim());
        await _settingService.SetValueAsync("contact_map_url", mapEmbedUrl);
        // Instagram, İletişim ve Sosyal Bağlantılar ekranında sosyal bağlantılar kartına taşındı; eski form gönderirse yazılır.
        if (Sent("instagramUrl"))
            await _settingService.SetValueAsync("instagram_url", instagramUrl?.Trim());

        // Sadece rakamları sakla, wa.me formatına uygun olsun
        var cleanedWhatsapp = new string((whatsappNumber ?? "").Where(char.IsDigit).ToArray());
        await _settingService.SetValueAsync("whatsapp_number", cleanedWhatsapp);

        // Eski form (alanlar yokken) gönderirse yeni ayarlara dokunulmaz.
        foreach (var lang in GuestContactInfo.PanelLanguages)
        {
            if (Sent("hours" + Capitalized(lang)))
                await _settingService.SetValueAsync(GuestContactInfo.HoursKey(lang), Blank(hours[lang]));
            if (Sent("directions" + Capitalized(lang)))
                await _settingService.SetValueAsync(GuestContactInfo.DirectionsKey(lang), Blank(directions[lang]?.Replace("\r\n", "\n")));
        }
        if (Sent("mapDisabled"))
            await _settingService.SetValueAsync(IVA.HotelManagement.Core.Helpers.MapEmbed.DisabledKey, mapDisabled ? "true" : null);

        TempData["SuccessMessage"] = "İletişim bilgileri güncellendi.";
        return RedirectToIndexWithTab(returnTab);
    }

    [HttpPost("UpdateBusinessIdentity")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateBusinessIdentity")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateBusinessIdentity(
        string? siteName,
        string? businessName,
        string? businessType,
        string? tagline,
        string? footerText,
        string? facebookUrl,
        string? youtubeUrl,
        string? googleBusinessUrl,
        string? googleAnalyticsId,
        string? returnTab,
        string? reservationCodePrefix = null,
        string? instagramUrl = null)
    {
        // Menü yeniden gruplaması (06.11.2026): eski tek kart ekranlara bölündü (Ana Sayfa ve Marka — 16.11.2026'dan beri
        // otel adı/işletme adı/türü de burada, Tesis Kimliği ekranı kaldırıldı; Konaklama ve Rezervasyon Kuralları;
        // İletişim ve Sosyal Bağlantılar). Her kart yalnız kendi alanlarını gönderir;
        // gönderilmeyen alan olduğu gibi kalır. Form gövdesi olmayan doğrudan çağrı eski davranışla bütün alanları yazar.
        var identity = Sent("siteName") || Sent("businessName") || Sent("businessType");
        if (identity && (string.IsNullOrWhiteSpace(siteName) || string.IsNullOrWhiteSpace(businessName)))
        {
            TempData["ErrorMessage"] = "Site adı ve işletme adı zorunludur.";
            return RedirectToIndexWithTab(returnTab);
        }

        var prefix = ReservationCode.NormalizePrefix(reservationCodePrefix);
        if (Sent("reservationCodePrefix") && (prefix.Length > 10 || prefix.Any(c => !char.IsAsciiLetterOrDigit(c))))
        {
            TempData["ErrorMessage"] = "Rezervasyon no öneki en fazla 10 İngilizce harf veya rakam içermelidir.";
            return RedirectToIndexWithTab(returnTab);
        }

        var gaIdValue = (googleAnalyticsId ?? "").Trim().ToUpperInvariant();
        if (Sent("googleAnalyticsId") && gaIdValue.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(gaIdValue, "^G-[A-Z0-9]{4,20}$"))
        {
            TempData["ErrorMessage"] = "Google Analytics ölçüm kimliği G-XXXXXXXXXX biçiminde olmalıdır.";
            return RedirectToIndexWithTab(returnTab);
        }

        string? businessTypeValue = null;
        if (identity)
        {
            // Tek tür listesi (BusinessTypes): listede olmayan eski bir kayıt yalnız aynen geri gönderilirse korunur.
            var currentBusinessType = await _settingService.GetValueAsync(BusinessTypes.SettingKey);
            businessTypeValue = BusinessTypes.Normalize(businessType ?? "", currentBusinessType);
            if (businessTypeValue == null)
            {
                TempData["ErrorMessage"] = "Geçersiz işletme tipi.";
                return RedirectToIndexWithTab(returnTab);
            }
        }

        if (identity)
        {
            await _settingService.SetValueAsync("site_name", siteName!.Trim());
            await _settingService.SetValueAsync("business_name", businessName!.Trim());
            await _settingService.SetValueAsync(BusinessTypes.SettingKey, businessTypeValue);
            // Misafir sitesinin yapısal verisi bu türü göstersin (eskiden yalnız sihirbaz yazıyordu).
            if (BusinessTypes.Find(businessTypeValue!) is { } businessTypeOption)
                await _settingService.SetValueAsync(BusinessTypes.SchemaSettingKey, businessTypeOption.SchemaType);
        }
        if (Sent("reservationCodePrefix"))
            await _settingService.SetValueAsync(ReservationCode.SettingKey, prefix);
        if (Sent("tagline"))
            await _settingService.SetValueAsync("site_tagline", tagline?.Trim());
        if (Sent("footerText"))
            await _settingService.SetValueAsync("footer_text", footerText?.Trim());
        if (Sent("facebookUrl"))
            await _settingService.SetValueAsync("facebook_url", facebookUrl?.Trim());
        if (Sent("youtubeUrl"))
            await _settingService.SetValueAsync("youtube_url", youtubeUrl?.Trim());
        if (Sent("googleBusinessUrl"))
            await _settingService.SetValueAsync("google_business_url", googleBusinessUrl?.Trim());
        if (Sent("googleAnalyticsId"))
            await _settingService.SetValueAsync("google_analytics_id", gaIdValue);
        // Instagram yeni alandır: yalnız formda açıkça gönderilirse yazılır (İletişim ve Sosyal Bağlantılar kartı).
        if (FormHas("instagramUrl"))
            await _settingService.SetValueAsync("instagram_url", instagramUrl?.Trim());

        TempData["SuccessMessage"] = AdminMenu.ResolveSettingsSection(returnTab).Tab switch
        {
            "marka" => identity ? "Otel adı ve tanıtım bilgileri kaydedildi." : "Slogan ve alt bilgi kaydedildi.",
            "kurallar" => "Rezervasyon numarası öneki kaydedildi.",
            "iletisim" => "Sosyal bağlantılar kaydedildi.",
            _ => "Bilgiler kaydedildi."
        };
        return RedirectToIndexWithTab(returnTab);
    }

    /// <summary>İstek bir form gövdesi taşıyor ve alanı içeriyor.</summary>
    private bool FormHas(string field) =>
        HttpContext?.Request is { HasFormContentType: true } request && request.Form.ContainsKey(field);

    /// <summary>
    /// Alan formda gönderildi mi? Form gövdesi olmayan doğrudan çağrıda (birim testleri, eski istemci) bütün alanlar
    /// gönderilmiş sayılır; bölünmüş kartlar yalnız kendi alanlarını yazar.
    /// </summary>
    private static string Capitalized(string lang) => char.ToUpperInvariant(lang[0]) + lang[1..];

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private bool Sent(string field) =>
        HttpContext?.Request is not { HasFormContentType: true } request || request.Form.ContainsKey(field);

    // Heritage (03.10.2026 K3): giriş/çıkış saati, evcil hayvan, sigara — site genelinde tek ayar (StayPolicy).
    // Oda detayı ve rezervasyon ekranları buradan okur; evcil hayvan/sigara önceden panelden düzenlenemiyordu.
    [HttpPost("UpdateStayPolicy")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateStayPolicy")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateStayPolicy(
        string? checkInTime, string? checkOutTime, string? petsPolicy, string? smokingPolicy, string? returnTab)
    {
        var checkIn = StayPolicy.ParseTime(checkInTime);
        var checkOut = StayPolicy.ParseTime(checkOutTime);
        if (checkIn == null || checkOut == null)
        {
            TempData["ErrorMessage"] = "Giriş ve çıkış saati SS:dd biçiminde girilmelidir.";
            return RedirectToIndexWithTab(returnTab);
        }
        if (!IsFlagValue(petsPolicy) || !IsFlagValue(smokingPolicy))
        {
            TempData["ErrorMessage"] = "Geçersiz evcil hayvan ya da sigara seçimi.";
            return RedirectToIndexWithTab(returnTab);
        }

        await _settingService.SetValueAsync(StayPolicy.CheckInTimeKey, StayPolicy.FormatTime(checkIn.Value));
        await _settingService.SetValueAsync(StayPolicy.CheckOutTimeKey, StayPolicy.FormatTime(checkOut.Value));
        await _settingService.SetValueAsync(StayPolicy.PetsKey, StayPolicy.FormatFlag(StayPolicy.ParseFlag(petsPolicy)));
        await _settingService.SetValueAsync(StayPolicy.SmokingKey, StayPolicy.FormatFlag(StayPolicy.ParseFlag(smokingPolicy)));

        TempData["SuccessMessage"] = "Konaklama koşulları kaydedildi.";
        return RedirectToIndexWithTab(returnTab);

        static bool IsFlagValue(string? v) => string.IsNullOrWhiteSpace(v) || StayPolicy.ParseFlag(v) != null;
    }

    [HttpPost("UpdateReservationRules")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateReservationRules")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateReservationRules(
        string checkInTime,
        string checkOutTime,
        int maximumChildCount,
        string? returnTab)
    {
        if (!TimeOnly.TryParse(checkInTime, out _) || !TimeOnly.TryParse(checkOutTime, out _))
        {
            TempData["ErrorMessage"] = "Giriş ve çıkış saatleri geçerli olmalıdır.";
            return RedirectToIndexWithTab(returnTab);
        }

        await _settingService.SetValueAsync("checkin_time", checkInTime);
        await _settingService.SetValueAsync("checkout_time", checkOutTime);
        await _settingService.SetValueAsync("maximum_child_count", Math.Clamp(maximumChildCount, 0, 8).ToString());

        TempData["SuccessMessage"] = "Rezervasyon kuralları güncellendi.";
        return RedirectToIndexWithTab(returnTab);
    }

    // Vergi dökümü (Heritage TaxPolicy): açık/kapalı + KDV ve konaklama vergisi oranı.
    // Oranlar metin olarak okunur (tr kültüründe "2,5" de geçerli); model bağlama kullanılmaz.
    [HttpPost("UpdateTaxPolicy")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateTaxPolicy")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateTaxPolicy(bool enabled, string? vatRate, string? accommodationRate, string? returnTab)
    {
        decimal? Read(string? v) => string.IsNullOrWhiteSpace(v) ? 0 : TaxPolicy.ParseRate(v);
        var vat = Read(vatRate);
        var acc = Read(accommodationRate);
        if (vat == null || acc == null)
        {
            TempData["ErrorMessage"] = "Vergi oranı 0 ile 100 arasında bir sayı olmalıdır.";
            return RedirectToIndexWithTab(returnTab);
        }
        if (enabled && vat == 0 && acc == 0)
        {
            TempData["ErrorMessage"] = "Vergi dökümünü açmak için en az bir oran girin.";
            return RedirectToIndexWithTab(returnTab);
        }

        await _settingService.SetValueAsync(TaxPolicy.VatRateKey, TaxPolicy.FormatRate(vat.Value));
        await _settingService.SetValueAsync(TaxPolicy.AccommodationRateKey, TaxPolicy.FormatRate(acc.Value));
        await _settingService.SetValueAsync(TaxPolicy.EnabledKey, enabled ? "true" : "false");
        TempData["SuccessMessage"] = enabled ? "Vergi dökümü açıldı." : "Vergi dökümü ayarları kaydedildi (kapalı).";
        return RedirectToIndexWithTab(returnTab);
    }

    [HttpPost("UpdateLegalTexts")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateLegalTexts")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateLegalTexts(
        string? privacyPolicy,
        string? kvkkText,
        string? termsText,
        string? returnTab)
    {
        await _settingService.SetValueAsync("privacy_policy", privacyPolicy?.Trim());
        await _settingService.SetValueAsync("kvkk_text", kvkkText?.Trim());
        await _settingService.SetValueAsync("terms_text", termsText?.Trim());

        TempData["SuccessMessage"] = "Yasal metinler güncellendi.";
        return RedirectToIndexWithTab(returnTab);
    }

    // Heritage: şirket yasal bilgileri — misafir sitesinin alt bilgisi (_Layout) ve yasal sayfa taslakları (LegalDrafts)
    // bu anahtarları okur; hedefte önceden düzenleyen ekran yoktu. Ücretsiz iptal süresi İptal ve Ön Ödeme ekranında.
    [HttpPost("UpdateLegalInfo")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateLegalInfo")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateLegalInfo(string? companyTitle, string? mersis, string? kep, string? tradeRegistry, string? returnTab)
    {
        await _settingService.SetValueAsync("legal_company_title", (companyTitle ?? "").Trim());
        await _settingService.SetValueAsync("legal_mersis", (mersis ?? "").Trim());
        await _settingService.SetValueAsync("legal_kep", (kep ?? "").Trim());
        await _settingService.SetValueAsync("legal_trade_registry", (tradeRegistry ?? "").Trim());

        TempData["SuccessMessage"] = "Şirket yasal bilgileri güncellendi.";
        return RedirectToIndexWithTab(returnTab);
    }

    private IKbsSettingsStore? KbsStore => HttpContext?.RequestServices?.GetService(typeof(IKbsSettingsStore)) as IKbsSettingsStore;

    // Heritage (Site Ayarları → Entegrasyon → Jandarma KBS). SaaS: Modüller sekmesinde; bilgiler otelin şifreli entegrasyon
    // kaydında. Yetkili T.C. ve şifre boş bırakılırsa kayıtlı değer korunur; ikisi de yoksa entegrasyon etkinleştirilmez.
    [HttpPost("UpdateKbsSettings")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateKbsSettings")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateKbsSettings(string? facilityCode, string? authorizedIdentity, string? password,
        bool enabled, bool autoNotify, string? returnTab)
    {
        if (KbsStore is not { } store) return NotFound();
        var normalizedFacility = new string((facilityCode ?? "").Where(char.IsAsciiDigit).ToArray());
        var normalizedIdentity = new string((authorizedIdentity ?? "").Where(char.IsAsciiDigit).ToArray());

        if (normalizedFacility.Length != 6)
        {
            TempData["ErrorMessage"] = "KBS tesis kodu 6 rakam olmalıdır.";
            return RedirectToIndexWithTab(returnTab);
        }
        if (!string.IsNullOrWhiteSpace(authorizedIdentity) && !GuestIdentity.IsValidTc(normalizedIdentity))
        {
            TempData["ErrorMessage"] = "KBS yetkili T.C. kimlik numarası geçerli değil (11 hane).";
            return RedirectToIndexWithTab(returnTab);
        }
        if (password is { Length: > 100 })
        {
            TempData["ErrorMessage"] = "KBS web servis şifresi en fazla 100 karakter olabilir.";
            return RedirectToIndexWithTab(returnTab);
        }

        var current = await store.GetAsync();
        var settings = new KbsSettings
        {
            FacilityCode = normalizedFacility,
            // Okunamayan eski kayıttaki sırlar kullanılamaz; yeniden girilmeleri gerekir.
            AuthorizedIdentity = normalizedIdentity.Length > 0 ? normalizedIdentity : current.AuthorizedIdentity,
            Password = !string.IsNullOrEmpty(password) ? password : current.Password,
            AutoNotify = autoNotify
        };
        var secretsReady = settings.AuthorizedIdentity.Length == 11 && settings.Password.Length > 0;
        settings.Enabled = enabled && secretsReady;
        await store.SaveAsync(settings);

        if (settings.Enabled)
            TempData["SuccessMessage"] = "KBS ayarları şifreli olarak kaydedildi ve entegrasyon etkinleştirildi.";
        else if (!enabled)
            TempData["SuccessMessage"] = "KBS ayarları kaydedildi ve entegrasyon kapalı bırakıldı.";
        else
            TempData["ErrorMessage"] = "Yetkili T.C. veya web servis şifresi eksik olduğu için KBS etkinleştirilemedi.";
        return RedirectToIndexWithTab(returnTab);
    }

    // Heritage: misafir rezervasyonunda kimlik numarası zorunlu mu. Numara otel bazlı şifreli saklanır; SaaS'ta koruyucu otel
    // bağlamıyla her zaman hazır olduğu için Heritage'daki "anahtar yok" kilidi gerekmez.
    [HttpPost("UpdateIdentityRequirement")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateIdentityRequirement")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateIdentityRequirement(bool required, string? returnTab)
    {
        await _settingService.SetValueAsync(GuestIdentity.RequiredKey, required ? "true" : null);
        TempData["SuccessMessage"] = required
            ? "Misafir rezervasyonunda kimlik numarası artık zorunlu."
            : "Misafir rezervasyonunda kimlik numarası isteğe bağlı.";
        return RedirectToIndexWithTab(returnTab);
    }

    /// <summary>Panelde seçilebilecek site dilleri: platformda açık diller; bu otelde açık olanlar işaretli.</summary>
    public sealed record SiteLanguageOption(string Code, string Name, bool IsDefault, bool Enabled);

    private async Task<List<SiteLanguageOption>> SiteLanguageOptionsAsync(string? siteLanguagesValue)
    {
        if (HttpContext?.RequestServices is not { } services || services.GetService<ILanguageService>() is not { } languageService) return new();
        var selected = SiteLanguages.Parse(siteLanguagesValue);
        return (await languageService.GetAllLanguagesAsync())
            .Where(l => l.IsActive)
            .Select(l => new SiteLanguageOption(l.Code, l.Name, l.IsDefault, SiteLanguages.Allows(selected, l.Code, l.IsDefault)))
            .ToList();
    }

    // Otelin misafir sitesinde açık diller (site_languages). Dil satırları platformda ortaktır; otel yalnız açık olanlardan seçer.
    [HttpPost("UpdateSiteLanguages")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateSiteLanguages")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateSiteLanguages(string[]? languages, string? returnTab)
    {
        var options = await SiteLanguageOptionsAsync(null);
        var defaultCode = options.FirstOrDefault(o => o.IsDefault)?.Code ?? "tr";
        var chosen = (languages ?? []).Where(code => options.Any(o => o.Code == code && !o.IsDefault)).Distinct().ToList();
        await _settingService.SetValueAsync(SiteLanguages.SettingKey, SiteLanguages.Serialize(defaultCode, chosen));
        TempData["SuccessMessage"] = "Site dilleri kaydedildi.";
        return RedirectToIndexWithTab(returnTab);
    }

    public const int MetaDescriptionMaxLength = 300;

    // Heritage SEO / Google Ayarları kartı (SEO Kontrol ekranında). SaaS: değerler misafir sitesinin <head>'ine ve çerez onayıyla
    // yüklenen ölçüm betiğine girdiği için biçimleri denetlenir; doğrulama kodu meta etiketinin tamamı yapıştırılsa da içeriği alınır.
    [HttpPost("UpdateSeoSettings")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateSeoSettings")]
    [HttpPost("/Admin/Seo/UpdateSeoSettings")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateSeoSettings(string? metaDescription, string? metaDescriptionEn, string? metaDescriptionAr,
        string? googleAnalyticsId, string? googleSiteVerification, string? returnTab)
    {
        IActionResult Back() => string.Equals(returnTab, "seo", StringComparison.OrdinalIgnoreCase)
            ? Redirect("/Admin/Seo")
            : RedirectToIndexWithTab(returnTab);

        var metas = new[] { metaDescription, metaDescriptionEn, metaDescriptionAr }
            .Select(m => string.Join(' ', (m ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))).ToArray();
        if (metas.Any(m => m.Length > MetaDescriptionMaxLength))
        {
            TempData["ErrorMessage"] = $"Meta açıklama en fazla {MetaDescriptionMaxLength} karakter olabilir.";
            return Back();
        }
        var gaId = (googleAnalyticsId ?? "").Trim().ToUpperInvariant();
        if (gaId.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(gaId, "^G-[A-Z0-9]{4,20}$"))
        {
            TempData["ErrorMessage"] = "Google Analytics ölçüm kimliği G-XXXXXXXXXX biçiminde olmalıdır.";
            return Back();
        }
        var verification = SiteVerificationCode(googleSiteVerification);
        if (verification == null)
        {
            TempData["ErrorMessage"] = "Search Console doğrulama kodu geçersiz (harf, rakam, - ve _ ; en fazla 120 karakter).";
            return Back();
        }

        await _settingService.SetValueAsync("meta_description_tr", metas[0]);
        await _settingService.SetValueAsync("meta_description_en", metas[1]);
        await _settingService.SetValueAsync("meta_description_ar", metas[2]);
        await _settingService.SetValueAsync("google_analytics_id", gaId);
        await _settingService.SetValueAsync("google_site_verification", verification);
        TempData["SuccessMessage"] = "SEO / Google ayarları güncellendi.";
        return Back();
    }

    /// <summary>Boş → ""; meta etiketinin tamamı yapıştırıldıysa content değeri; geçersizse null.</summary>
    public static string? SiteVerificationCode(string? input)
    {
        var value = (input ?? "").Trim();
        if (value.Length == 0) return "";
        var tag = System.Text.RegularExpressions.Regex.Match(value, "content\\s*=\\s*([\"'])(.*?)\\1",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (tag.Success) value = tag.Groups[2].Value.Trim();
        return value.Length <= 120 && System.Text.RegularExpressions.Regex.IsMatch(value, "^[A-Za-z0-9_-]+$") ? value : null;
    }

    [HttpPost("UpdateNotificationPreferences")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateNotificationPreferences")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateNotificationPreferences(
        bool notifyNewReservation,
        bool notifyCancellation,
        bool notifyPayment,
        bool notifyCheckInReminder,
        bool notifyIcal,
        string? returnTab)
    {
        await _settingService.SetValueAsync("notify_new_reservation", notifyNewReservation ? "true" : "false");
        await _settingService.SetValueAsync("notify_cancellation", notifyCancellation ? "true" : "false");
        await _settingService.SetValueAsync("notify_payment", notifyPayment ? "true" : "false");
        await _settingService.SetValueAsync("notify_checkin_reminder", notifyCheckInReminder ? "true" : "false");
        await _settingService.SetValueAsync("notify_ical", notifyIcal ? "true" : "false");

        TempData["SuccessMessage"] = "Bildirim tercihleri güncellendi.";
        return RedirectToIndexWithTab(returnTab);
    }

    [HttpPost("UpdateEmailSettings")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateEmailSettings")]
    [SmtpAdministrator]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateEmailSettings(
        bool enabled,
        string host,
        int port,
        string securityMode,
        string username,
        string? password,
        string fromEmail,
        string fromName,
        string adminEmails,
        int reminderDaysBefore,
        string? returnTab)
    {
        var validSecurityModes = new[] { "None", "StartTls", "SslOnConnect", "Auto" };
        if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535 ||
            string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(fromEmail) ||
            !validSecurityModes.Contains(securityMode))
        {
            TempData["ErrorMessage"] = "SMTP sunucusu, port, kullanıcı adı, gönderen adresi ve güvenlik tipi zorunludur.";
            return RedirectToIndexWithTab(returnTab);
        }

        var recipients = (adminEmails ?? string.Empty)
            .Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        try
        {
            _ = new MailAddress(fromEmail.Trim());
            foreach (var recipient in recipients)
                _ = new MailAddress(recipient);
        }
        catch (FormatException)
        {
            TempData["ErrorMessage"] = "Gönderen veya bildirim alıcılarından biri geçerli bir e-posta adresi değil.";
            return RedirectToIndexWithTab(returnTab);
        }

        await _mailConfiguration.SaveSettingsAsync(new SmtpSettings
        {
            Host = host,
            Port = port,
            SecurityMode = securityMode,
            Username = username,
            FromEmail = fromEmail,
            FromName = fromName,
            IsEnabled = enabled,
            AdminEmail = string.Join(",", recipients),
            ReminderDaysBefore = reminderDaysBefore
        }, password);

        TempData["SuccessMessage"] = "E-posta ayarları güncellendi.";
        return RedirectToIndexWithTab(returnTab);
    }

    [HttpPost("SendTestEmail")]
    [HttpPost(AdminMenu.SettingsRoute + "/SendTestEmail")]
    [SmtpAdministrator]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SendTestEmail(string testEmail, string? returnTab)
    {
        try
        {
            _ = new MailAddress(testEmail);
        }
        catch (FormatException)
        {
            TempData["ErrorMessage"] = "Geçerli bir test e-posta adresi girin.";
            return RedirectToIndexWithTab(returnTab);
        }

        // Gönderim EmailService'te en fazla ~20 sn sürer (proxy zaman aşımının altında); hata türüne göre açık mesaj döner.
        var (success, error) = await _emailService.SendEmailAsync(
            testEmail.Trim(),
            "Test Alıcısı",
            "E-posta bağlantı testi",
            "<h2>E-posta bağlantısı başarılı</h2><p>Bu mesaj yönetim panelindeki SMTP ayarları kullanılarak gönderildi.</p>");

        TempData[success ? "SuccessMessage" : "ErrorMessage"] = success
            ? $"Test e-postası {testEmail.Trim()} adresine gönderildi."
            : error is null or IVA.HotelManagement.Infrastructure.Services.EmailService.GenericError
                ? "Test e-postası gönderilemedi. SMTP bağlantısını ve hesap ayarlarını kontrol edin."
                : "Test e-postası gönderilemedi. " + error;

        return RedirectToIndexWithTab(returnTab);
    }

    // ── Ödeme Yöntemleri (16.11.2026): her yöntem kartı kendi kaydını yapar (sayfa yenilenmez, kısa bildirim). ──

    /// <summary>
    /// Havale / EFT kartı. Anahtar ayrı ayardır (<see cref="PaymentMethods.BankTransferEnabledSettingKey"/>); IBAN olmadan
    /// açılmaz, kapatınca IBAN silinmez. IBAN TR + 24 rakam ve sağlama hanesiyle denetlenir, dörderli gruplanarak saklanır.
    /// Kayıtlı IBAN değişmeden gelirse yeniden denetlenmez (eski kayıtlı otel anahtarı kapatabilsin).
    /// </summary>
    [HttpPost("UpdateBankTransfer")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateBankTransfer")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateBankTransfer(bool enabled, string? bankName, string? bankIban, string? bankAccountHolder,
        string? returnTab)
    {
        var stored = await _settingService.GetValueAsync("payment_bank_iban");
        var iban = IbanRules.Normalize(bankIban);
        var unchanged = iban == IbanRules.Normalize(stored);
        if (iban.Length > 0 && !unchanged)
        {
            var error = !iban.StartsWith("TR", StringComparison.Ordinal)
                ? "IBAN TR ile başlamalı ve 26 karakter olmalıdır."
                : IbanRules.Validate(iban);
            if (error != null) return await PaymentResultAsync(returnTab, "error", error + " Havale bilgileri kaydedilmedi.");
        }
        if (enabled && iban.Length == 0)
            return await PaymentResultAsync(returnTab, "error", "Havaleyi açmak için önce IBAN girin.");
        if (bankName?.Trim().Length > 100 || bankAccountHolder?.Trim().Length > 150)
            return await PaymentResultAsync(returnTab, "error", "Banka adı ya da hesap sahibi çok uzun.");

        await _settingService.SetValueAsync("payment_bank_name", bankName?.Trim());
        await _settingService.SetValueAsync("payment_bank_account_holder", bankAccountHolder?.Trim());
        await _settingService.SetValueAsync("payment_bank_iban", iban.Length == 0 ? null : unchanged ? stored : IbanRules.Format(iban));
        await _settingService.SetValueAsync(PaymentMethods.BankTransferEnabledSettingKey, enabled ? "true" : "false");
        return await PaymentResultAsync(returnTab, "success",
            enabled ? "Havale / EFT açık; misafir IBAN'ınızı görür." : "Havale / EFT kapalı; IBAN saklanır ama misafire gösterilmez.");
    }

    [HttpPost("UpdatePayAtHotel")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdatePayAtHotel")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdatePayAtHotel(bool enabled, string? returnTab)
    {
        await _settingService.SetValueAsync(PaymentMethods.PayAtHotelSettingKey, enabled ? "true" : "false");
        return await PaymentResultAsync(returnTab, "success", enabled ? "Otelde ödeme açık." : "Otelde ödeme kapalı.");
    }

    /// <summary>Western Union ("Diğer yöntemler"): alıcı adı girilince misafire sunulur, boşaltılınca kapanır.</summary>
    [HttpPost("UpdateWesternUnion")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateWesternUnion")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateWesternUnion(string? wuReceiverName, string? wuReceiverCountry,
        string? wuNoteTr, string? wuNoteEn, string? wuNoteAr, string? returnTab)
    {
        await _settingService.SetValueAsync("payment_wu_receiver_name", wuReceiverName?.Trim());
        await _settingService.SetValueAsync("payment_wu_receiver_country", wuReceiverCountry?.Trim());
        await _settingService.SetValueAsync("payment_wu_note_tr", wuNoteTr?.Trim());
        await _settingService.SetValueAsync("payment_wu_note_en", wuNoteEn?.Trim());
        await _settingService.SetValueAsync("payment_wu_note_ar", wuNoteAr?.Trim());
        return await PaymentResultAsync(returnTab, "success", string.IsNullOrWhiteSpace(wuReceiverName)
            ? "Western Union bilgileri kaydedildi; alıcı adı boş olduğu için misafire sunulmuyor."
            : "Western Union bilgileri kaydedildi.");
    }

    private bool IsTenantOwner(out Guid tenantId)
    {
        var tenant = HttpContext?.RequestServices?.GetService<ITenantContext>();
        tenantId = tenant?.IsResolved == true ? tenant.Tenant.Id : Guid.Empty;
        return tenant?.IsResolved == true && tenant.Role == IVA.HotelManagement.Core.Entities.TenantRole.Owner;
    }

    // Ele geçirilmiş bir oturum ödemeleri başka hesaba yönlendiremesin: şifre (ve açıksa doğrulama kodu) yeniden istenir.
    private async Task<bool> OwnerReauthenticatedAsync(string? password, string? code)
    {
        var users = HttpContext.RequestServices.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<IVA.HotelManagement.Core.Entities.ApplicationUser>>();
        var user = await users.GetUserAsync(User);
        if (user == null || await users.IsLockedOutAsync(user)) return false;
        var valid = !string.IsNullOrEmpty(password) && password.Length <= 1024 && await users.CheckPasswordAsync(user, password)
            && (!user.TwoFactorEnabled || await users.VerifyTwoFactorTokenAsync(user,
                Microsoft.AspNetCore.Identity.TokenOptions.DefaultAuthenticatorProvider, (code ?? "").Replace(" ", "").Replace("-", "")));
        if (!valid) { await users.AccessFailedAsync(user); return false; }
        await users.ResetAccessFailedCountAsync(user);
        return true;
    }

    /// <summary>
    /// Kartla ödemeyi duraklat / yeniden aç (Sanal POS tasarımı §2.2): yalnız otel sahibi, şifre (ve açıksa doğrulama kodu)
    /// ile. Anahtar değiştirmez; yalnız yeni ödemeyi durdurur, alınmış ödemelerin iadesi çalışır. Denetim satırı ve
    /// "Ödeme ayarları değiştirildi" e-postası platform değişikliğiyle aynıdır.
    /// </summary>
    [HttpPost("UpdateCardPayment")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateCardPayment")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateCardPayment(bool enabled, string? currentPassword, string? authenticatorCode, string? returnTab)
    {
        if (!IsTenantOwner(out var tenantId)) return StatusCode(StatusCodes.Status403Forbidden);
        if (!await OwnerReauthenticatedAsync(currentPassword, authenticatorCode))
            return await PaymentResultAsync(returnTab, "error", "Şifre veya doğrulama kodu hatalı; kartla ödeme değiştirilmedi.");

        var actor = new IVA.HotelManagement.Web.Services.PaymentCredentialActor(IVA.HotelManagement.Core.Entities.PaymentCredentialAudit.SourceOwner,
            User.FindFirstValue(System.Security.Claims.ClaimTypes.NameIdentifier),
            User.FindFirstValue(System.Security.Claims.ClaimTypes.Email) ?? User.Identity?.Name ?? "");
        try
        {
            await HttpContext.RequestServices.GetRequiredService<IVA.HotelManagement.Web.Services.TenantPaymentCredentialService>()
                .SetEnabledAsync(tenantId, enabled, actor, HttpContext.RequestAborted);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return await PaymentResultAsync(returnTab, "error", ex.Message);
        }
        return await PaymentResultAsync(returnTab, "success", enabled
            ? "Kartla ödeme yeniden açıldı."
            : "Kartla ödeme duraklatıldı. Yeni ödeme alınmaz; alınmış ödemelerin iadesi çalışır.");
    }

    /// <summary>
    /// Eski otel sahibi anahtar formu (16.11.2026'da kalktı): POS anahtarlarını yalnız platform girer (Platform/Detail,
    /// "Online ödeme"). Panelden gelen anahtar isteği hiçbir şey yazmadan 403 alır; kayıtlı anahtarlar silinmez.
    /// </summary>
    [HttpPost("UpdatePaymentProvider")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdatePaymentProvider")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> UpdatePaymentProvider(string? apiKey, string? secretKey, string? environment, bool enabled, bool confirmLive,
        string? currentPassword, string? authenticatorCode, string? returnTab) =>
        Task.FromResult<IActionResult>(StatusCode(StatusCodes.Status403Forbidden));

    [HttpPost("UpdateOnlinePayment")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateOnlinePayment")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public IActionResult UpdateOnlinePayment(string? enabled, string? returnTab) => Forbid();

    [HttpPost("UpdateReservationInfo")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateReservationInfo")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateReservationInfo(
        string? infoTr,
        string? infoEn,
        string? infoAr,
        string? returnTab)
    {
        // W-03: eski sabit varsayılan metin aynen geri gelirse kaydedilmez (otelin notu sayılmaz).
        await _settingService.SetValueAsync(ReservationInfoNotes.SettingKey("tr"), ReservationInfoNotes.Effective(infoTr) ?? string.Empty);
        await _settingService.SetValueAsync(ReservationInfoNotes.SettingKey("en"), ReservationInfoNotes.Effective(infoEn) ?? string.Empty);
        await _settingService.SetValueAsync(ReservationInfoNotes.SettingKey("ar"), ReservationInfoNotes.Effective(infoAr) ?? string.Empty);

        TempData["SuccessMessage"] = "Bilgilendirme notları kaydedildi.";
        return RedirectToIndexWithTab(returnTab);
    }

    // Döviz gösterimi (16.11.2026): Döviz Kurları ekranı kaldırıldı; otelde yalnız misafir sitesindeki yaklaşık döviz gösterimi
    // seçimi kalır. Kurları ve API anahtarını platform yönetir (docs/EXCHANGE_RATES_PLATFORM.md).
    [HttpPost("UpdateExchangeDisplay")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateExchangeDisplay")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateExchangeDisplay(bool enabled, string? returnTab)
    {
        var value = enabled ? "true" : "false";
        await _settingService.SetValueAsync(ExchangeRateApiKey.GuestDisplaySettingKey, value);
        await _settingService.SetValueAsync("exchange_rates_enabled", value);
        return await PaymentResultAsync(returnTab, "success",
            enabled ? "Misafir sitesinde yaklaşık döviz karşılığı gösterilecek." : "Döviz gösterimi kapatıldı.");
    }

    [HttpPost("UpdatePaymentTimeouts")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdatePaymentTimeouts")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdatePaymentTimeouts(
        int creditCardMinutes,
        int bankTransferHours,
        int westernUnionHours,
        string? returnTab, int? agencyHours = null)
    {
        if (!ModelState.IsValid || agencyHours is < 1 or > AgencyApprovalTimeout.MaxHours)
            return await PaymentResultAsync(returnTab, "error", $"Acente onay süresi 1–{AgencyApprovalTimeout.MaxHours} saat arasında olmalı.");

        if (creditCardMinutes < 1) creditCardMinutes = 1;
        if (bankTransferHours < 1) bankTransferHours = 1;
        if (westernUnionHours < 1) westernUnionHours = 1;

        await _settingService.SetValueAsync("reservation_timeout_creditcard_minutes", creditCardMinutes.ToString());
        await _settingService.SetValueAsync("reservation_timeout_banktransfer_hours", bankTransferHours.ToString());
        await _settingService.SetValueAsync("reservation_timeout_westernunion_hours", westernUnionHours.ToString());

        if (agencyHours.HasValue)
            await _settingService.SetValueAsync(AgencyApprovalTimeout.SettingKey, agencyHours.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));

        return await PaymentResultAsync(returnTab, "success", "Rezervasyon süre aşımı ayarları kaydedildi.");
    }

    // UpdateICalSettings buradan kaldırıldı — /Admin/Calendar/IcalSettings sayfasına
    // taşındı (06.07.2026), oraya bkz. CalendarController.UpdateSyncLimits.


    [HttpPost("UpdateModules")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateModules")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public IActionResult UpdateModules() => Forbid();

    /// <summary>TempData anahtarı: doğrulamadan geçmeyen tema formunun girilen değerleri (form bunlarla geri döner).</summary>
    public const string ThemeDraftKey = "ThemeDraft";

    /// <summary>
    /// Tema kaydı (docs/THEME_REDESIGN.md §7). Değerler satır içi &lt;style&gt;'a basıldığı için beyaz listeden geçer
    /// (ThemeSettings.Validate). Ya hep ya hiç: tek bir geçersiz alan varsa hiçbir değer yazılmaz, form girilen
    /// değerlerle geri döner. Okunabilirlik eşiğinin altındaki renkler kaydı engellemez; uyarı ve önerilen değer
    /// kayıt mesajına eklenir (karar §12-3). theme_preset artık yazılmaz (eski kayıtlar için yalnız okunur).
    /// theme_palette_id yalnız bir takım kartı seçiliyse gelir ve katalogdaki kimliklerden biri olmalıdır
    /// (docs/THEME_PALETTES.md §2); boş gelirse kayıtlı değer olduğu gibi kalır.
    /// </summary>
    [HttpPost("UpdateTheme")]
    [HttpPost(AdminMenu.SettingsRoute + "/UpdateTheme")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateTheme(
        string? colorPrimary,
        string? colorAccent,
        string? colorBg,
        string? colorSurface,
        string? colorText,
        string? colorMuted,
        string? colorBorder,
        string? fontHeading,
        string? fontBody,
        string? btnRadius,
        string? cardRadius,
        string? themeMode,
        string? returnTab,
        string? themeId = null,
        string? layoutHeader = null,
        string? layoutHero = null,
        string? layoutHomeRooms = null,
        string? layoutRoomList = null,
        string? homeSections = null,
        string? homeIntroPageId = null,
        string? paletteId = null)
    {
        var tab = string.IsNullOrWhiteSpace(returnTab) ? "Theme" : returnTab;
        var result = ThemeSettings.Validate(new ThemeInput(
            themeId, colorPrimary, colorAccent, colorBg, colorSurface, colorText, colorMuted, colorBorder,
            fontHeading, fontBody, btnRadius, cardRadius, themeMode,
            layoutHeader, layoutHero, layoutHomeRooms, layoutRoomList, homeSections, paletteId));
        var errors = result.Errors.ToList();

        // Kısa tanıtımın kaynağı bu otelin yayındaki bir CMS sayfası olmalı (sayfa servisi tenant filtreli).
        string? introPageValue = null;
        if (!string.IsNullOrWhiteSpace(homeIntroPageId))
        {
            var pages = HttpContext?.RequestServices?.GetService<IPageService>();
            if (!int.TryParse(homeIntroPageId.Trim(), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var pageId)
                || pages == null
                || !(await pages.GetAllAsync()).Any(p => p.Id == pageId && p.IsPublished))
                errors.Add("Kısa tanıtım için bu otelin yayındaki bir sayfası seçilmeli.");
            else
                introPageValue = pageId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (errors.Count > 0)
        {
            TempData["ErrorMessage"] = "Tema ayarları kaydedilmedi. " + string.Join(" ", errors);
            TempData[ThemeDraftKey] = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string?>
            {
                [ThemeCatalog.KeyThemeId] = themeId,
                [ThemeCatalog.KeyPaletteId] = paletteId,
                [ThemeCatalog.KeyPrimary] = colorPrimary,
                [ThemeCatalog.KeyAccent] = colorAccent,
                [ThemeCatalog.KeyBg] = colorBg,
                [ThemeCatalog.KeySurface] = colorSurface,
                [ThemeCatalog.KeyText] = colorText,
                [ThemeCatalog.KeyMuted] = colorMuted,
                [ThemeCatalog.KeyBorder] = colorBorder,
                [ThemeCatalog.KeyFontHeading] = fontHeading,
                [ThemeCatalog.KeyFontBody] = fontBody,
                [ThemeCatalog.KeyButtonRadius] = btnRadius,
                [ThemeCatalog.KeyCardRadius] = cardRadius,
                [ThemeCatalog.KeyMode] = themeMode,
            });
            return RedirectToIndexWithTab(tab);
        }

        foreach (var (key, value) in result.Values)
            await _settingService.SetValueAsync(key, value);
        if (introPageValue != null)
            await _settingService.SetValueAsync(ThemeCatalog.KeyHomeIntroPageId, introPageValue);

        var saved = ThemeSettings.Resolve(await _settingService.GetAllAsync());
        var warnings = ThemeSettings.ContrastWarnings(saved);
        TempData["SuccessMessage"] = warnings.Count == 0
            ? "Tema ayarları güncellendi."
            : "Tema ayarları güncellendi. Okunabilirlik uyarısı: " + string.Join("; ", warnings.Select(w => w.Message)) + ".";
        return RedirectToIndexWithTab(tab);
    }
}
