using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using IVA.HotelManagement.Web.Services;
using IVA.HotelManagement.Web.Tenancy;

namespace IVA.HotelManagement.Web.Controllers.Admin;

/// <summary>
/// Döviz kurları (16.11.2026, docs/EXCHANGE_RATES_PLATFORM.md): otel panelindeki Döviz Kurları ekranı kaldırıldı. API anahtarı
/// otel bazlıdır ve yalnız platform yöneticisi otel detayından girer; kurları ExchangeRateRefreshWorker saatlik yazar. Otelde kalan tek
/// seçim "misafir sitesinde yaklaşık döviz göster" anahtarıdır (Ödeme Yöntemleri ekranı). Burada yalnız misafir sitesinin
/// kur uç noktası (site.js) ve eski adresin yönlendirmesi kalır.
/// </summary>
[Route("Admin/ExchangeRates")]
[Route("Admin/ExchangeRate")] // site.js /Admin/ExchangeRate/Rates kullanır.
public class ExchangeRateController : Controller
{
    /// <summary>Eski ekranın yeni yeri: Ödeme Yöntemleri → Döviz gösterimi kartı.</summary>
    public const string DisplaySettingsUrl = "/Admin/PaymentMethods#exchangeDisplay";

    private readonly ISiteSettingService _settingService;
    private readonly GuestExchangeRateCache _rates;
    private readonly TenantRequest _tenant;

    public ExchangeRateController(ISiteSettingService settingService, GuestExchangeRateCache rates, TenantRequest tenant)
    {
        _settingService = settingService;
        _rates = rates;
        _tenant = tenant;
    }

    [HttpGet("")]
    [Authorize(Roles = "Admin,Manager")]
    [RequirePermission("settings.view")]
    public IActionResult Index() => RedirectPermanent(DisplaySettingsUrl);

    [HttpGet("Rates")]
    [AllowAnonymous]
    public async Task<IActionResult> Rates()
    {
        var settings = await _settingService.GetAllAsync();
        // Otelin şifreli anahtarı varsa saklanan (saatlik yenilenen) kurlar döner; misafir isteği sağlayıcıya gitmez.
        var managedKeyActive = HttpContext.RequestServices.GetService<ITenantExchangeRateKey>() is { } key
            && await key.HasKeyAsync(HttpContext.RequestAborted);
        var rates = await _rates.GetAsync(_tenant.Tenant?.Id ?? Guid.Empty, settings, HttpContext.RequestAborted, managedKeyActive);
        Response.Headers.CacheControl = "no-store";
        return Json(new { usd = rates.Usd, sar = rates.Sar, updatedAt = rates.UpdatedAt });
    }
}
