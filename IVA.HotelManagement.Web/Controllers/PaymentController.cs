// IVA.HotelManagement.Web/Controllers/PaymentController.cs
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace IVA.HotelManagement.Web.Controllers;

public class PaymentController : Controller
{
    private readonly IPaymentManagementService _paymentService;
    private readonly IOnlinePaymentAvailability _onlinePayment;

    public PaymentController(IPaymentManagementService paymentService, IOnlinePaymentAvailability onlinePayment)
    {
        _paymentService = paymentService;
        _onlinePayment = onlinePayment;
    }

    // Ödeme bağlantısı (onay sayfası, e-posta). Heritage: GET yalnız özeti gösterir; sağlayıcı oturumu POST ile açılır.
    // Önceden bağlantıyı açmak oturum açıyordu: WhatsApp/e-posta önizlemesi ya da yenileme ödeme denemesi yazıyordu.
    // ?mode=deposit: onay sayfasındaki "Ön ödeme ile kesinleştir" (dondurulan ön ödeme; Heritage PrepaymentDeposit).
    // Requires the reservation's guest token (?t=) or a staff session; a numeric id alone is not enough.
    [HttpGet("/Payment/Checkout/{reservationId}")]
    [EnableRateLimiting("paymentByIp")]
    public async Task<IActionResult> Checkout(int reservationId, string? t, [FromServices] IReservationService reservations, string mode = "full", string? p = null, string currency = "TRY")
    {
        var link = await ResolveLinkAsync(reservationId, t, reservations);
        if (link == null)
            return NotFound();

        var amount = ResolveCustomAmount(reservationId, p, currency);
        if (p != null && amount == null)
            return SummaryView(link, null, "Ödeme bağlantısı geçersiz veya süresi dolmuş. Lütfen yeni bir bağlantı isteyin.");
        var quote = await _paymentService.QuotePaymentAsync(reservationId, NormalizeMode(mode), amount, currency);
        return SummaryView(link, quote.Success ? quote : null, quote.Success ? null : quote.ErrorMessage);
    }

    [HttpPost("/Payment/Checkout/{reservationId}")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("paymentByIp")]
    public async Task<IActionResult> CheckoutStart(int reservationId, [FromQuery] string? t, [FromServices] IReservationService reservations, [FromQuery] string mode = "full", [FromQuery] string? p = null, [FromQuery] string currency = "TRY")
    {
        var link = await ResolveLinkAsync(reservationId, t, reservations);
        if (link == null)
            return NotFound();

        var amount = ResolveCustomAmount(reservationId, p, currency);
        if (p != null && amount == null)
            return SummaryView(link, null, "Ödeme bağlantısı geçersiz veya süresi dolmuş. Lütfen yeni bir bağlantı isteyin.");
        mode = NormalizeMode(mode);
        var baseUrl = $"{Request.Scheme}://{Request.Host}";
        var ipAddress = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1";
        var result = await _paymentService.StartPaymentAsync(reservationId, baseUrl, ipAddress, link.Lang, mode, amount, currency);

        if (!result.Success)
        {
            // Hata özet sayfasında kalır (Heritage): kapora bağlantısı onay sayfasındaki "tamamını öde" düğmesine
            // dönüşmesin, misafir aynı tutarla yeniden deneyebilsin.
            var quote = await _paymentService.QuotePaymentAsync(reservationId, mode, amount, currency);
            return SummaryView(link, quote.Success ? quote : null, result.ErrorMessage);
        }

        ViewBag.ReservationId = reservationId;
        ViewBag.CheckoutFormContent = result.CheckoutFormContent;
        ViewBag.CheckoutKind = result.CheckoutKind;
        ViewBag.RedirectCheckout = result;
        GuestReservationAccess.ProtectResponse(Response);
        return View("Checkout");
    }

    private sealed record CheckoutLink(int ReservationId, string? AccessToken, string Lang);

    // Online ödeme açık mı ve istek bu rezervasyonu görebilir mi. null = sayfa yok (404).
    private async Task<CheckoutLink?> ResolveLinkAsync(int reservationId, string? t, IReservationService reservations)
    {
        if (!await _onlinePayment.IsAvailableAsync())
            return null;

        var accessToken = await reservations.GetGuestAccessTokenAsync(reservationId);
        if (!GuestReservationAccess.CanView(User, accessToken, t))
            return null;
        GuestReservationAccess.ProtectResponse(Response);

        var lang = HttpContext.Items["Lang"]?.ToString();
        return new CheckoutLink(reservationId, accessToken, lang is "tr" or "en" or "ar" ? lang : "tr");
    }

    private static string NormalizeMode(string? mode) => mode == "deposit" ? "deposit" : "full";

    private decimal? ResolveCustomAmount(int reservationId, string? token, string currency)
    {
        if (token == null) return null;
        var tenant = HttpContext.RequestServices.GetService<ITenantContext>();
        var protection = HttpContext.RequestServices.GetService<IDataProtectionProvider>();
        return tenant?.IsResolved == true && protection != null
            ? SignedPaymentLink.Read(protection, tenant.Tenant.Id, reservationId, token, DateTimeOffset.UtcNow, currency)
            : null;
    }

    private ViewResult SummaryView(CheckoutLink link, PaymentQuoteDto? quote, string? error)
        => View("CheckoutSummary", new PaymentCheckoutSummaryViewModel
        {
            Quote = quote,
            ErrorMessage = error,
            ConfirmationUrl = $"/{link.Lang}/Reservation/Confirmation/{link.ReservationId}{GuestAccessTokens.Query(link.AccessToken)}"
        });

    [HttpPost("/Payment/Callback/NestPay")]
    [IgnoreAntiforgeryToken]
    [RequestSizeLimit(32768)]
    public async Task<IActionResult> NestPayCallback([FromQuery] string cid, [FromQuery] string cbt, [FromQuery] string lang = "tr")
    {
        GuestReservationAccess.ProtectResponse(Response);
        if (!Request.HasFormContentType) return BadRequest("Ödeme bildirimi doğrulanamadı.");
        var form = await Request.ReadFormAsync();
        if (form.Count > 128 || form.Files.Count != 0 || form.Any(f => f.Value.Count != 1 || f.Key.Length > 128 || f.Value[0]?.Length > 4096))
            return BadRequest("Ödeme bildirimi doğrulanamadı.");
        var fields = form.ToDictionary(f => f.Key, f => (string?)f.Value[0], StringComparer.OrdinalIgnoreCase);
        var (success, error, reservationId, accessToken) = await _paymentService.CompleteFormPaymentAsync(cbt, cid, fields);
        if (reservationId == 0) return BadRequest("Ödeme bildirimi doğrulanamadı.");
        lang = lang is "tr" or "en" or "ar" ? lang : "tr";
        if (success) TempData["PaymentSuccess"] = "true";
        else TempData["ErrorMessage"] = error;
        return Redirect($"/{lang}/Reservation/Confirmation/{reservationId}{GuestAccessTokens.Query(accessToken)}");
    }

    // iyzico'dan dönen callback (3D Secure sonrası)
    [HttpPost("/Reservation/PaymentCallback")]
    [IgnoreAntiforgeryToken] // Provider posts a token; stored binding and signed server retrieval authenticate it.
    [RequestSizeLimit(8192)]
    public async Task<IActionResult> PaymentCallback([FromForm] string token, [FromQuery] string cid, [FromQuery] string lang = "tr")
    {
        lang = lang is "tr" or "en" or "ar" ? lang : "tr";
        // The callback is authenticated by the provider token bound to the payment, never by the browser session.
        // Only a verified binding yields a reservation id; the redirect then carries that reservation's guest token.
        var (success, error, reservationId, accessToken) = await _paymentService.CompletePaymentAsync(token, cid);
        if (reservationId == 0) return BadRequest("Ödeme bildirimi doğrulanamadı.");

        if (success)
            TempData["PaymentSuccess"] = "true";
        else
            TempData["ErrorMessage"] = error;

        return Redirect($"/{lang}/Reservation/Confirmation/{reservationId}{GuestAccessTokens.Query(accessToken)}");
    }
}
