using System.Security.Claims;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Platform;
using IVA.HotelManagement.Web.Tenancy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IVA.HotelManagement.Web.Controllers;

// Platform konsolu: "Yayınlar" (yarı otomatik kurulum). Yalnız platform sahibi (MFA'lı oturum) ve platform host'u.
// Bu ekran GitHub'a ya da sunucuya bağlanmaz; yalnız ReleaseCandidates satırını onaylar, kurulumu sunucudaki ajan yapar.
[Authorize, PlatformOwner]
[Route("Platform/Releases")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PlatformReleasesController(ReleaseCandidateService releases, ReleaseIdentity identity,
    IOptions<TenantHostingOptions> hosting, TenantRequest request, ILogger<PlatformReleasesController> logger) : Controller
{
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        if (!hosting.Value.EnableMultiTenantHosting || !request.IsPlatform) context.Result = NotFound();
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
        => View("~/Views/Platform/Releases.cshtml", new Models.PlatformReleasesViewModel { Overview = await releases.ListAsync(identity.Commit, ct) });

    [HttpPost("{id:guid}/Approve"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Approve(Guid id, string? confirm, string? rollbackText, CancellationToken ct)
    {
        // Tarayıcı onayına ek olarak formdaki onay alanı: yanlışlıkla gönderilen istek kurulum başlatmaz.
        if (confirm != "yes") { TempData["PlatformError"] = "Kurulum onaylanmadı."; return RedirectToAction(nameof(Index)); }
        var result = await releases.ApproveAsync(id, identity.Commit, ActorId, User.Identity?.Name, rollbackText, ct);
        if (result.Outcome == ReleaseApprovalOutcome.NotFound) return NotFound();
        if (result.Outcome == ReleaseApprovalOutcome.Approved)
        {
            // Yeniden deneme de normal onay gibi kaydedilir (satırda onaylayan/zaman, uygulama logunda uyarı).
            logger.LogWarning("Platform release approved: {ReleaseCandidateId} by {ActorId} (retry: {Retry})", id, ActorId, result.Retry);
            TempData["PlatformMessage"] = result.Message;
        }
        else TempData["PlatformError"] = result.Message;
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("{id:guid}/Cancel"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Cancel(Guid id, CancellationToken ct)
    {
        if (await releases.CancelApprovalAsync(id, User.Identity?.Name, ct))
        {
            logger.LogWarning("Platform release approval cancelled: {ReleaseCandidateId} by {ActorId}", id, ActorId);
            TempData["PlatformMessage"] = "Onay geri alındı; sürüm kurulmayacak.";
        }
        else TempData["PlatformError"] = "Onay geri alınamadı: kurulum başlamış ya da sürümün durumu değişmiş.";
        return RedirectToAction(nameof(Index));
    }

    private string ActorId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";

    public static string StatusName(ReleaseCandidateStatus status) => status switch
    {
        ReleaseCandidateStatus.Available => "Kurulabilir",
        ReleaseCandidateStatus.Approved => "Onaylandı",
        ReleaseCandidateStatus.Installing => "Kuruluyor",
        ReleaseCandidateStatus.Installed => "Kuruldu",
        ReleaseCandidateStatus.Failed => "Başarısız",
        ReleaseCandidateStatus.RolledBack => "Geri alındı",
        ReleaseCandidateStatus.Rejected => "Reddedildi",
        ReleaseCandidateStatus.Superseded => "Yenisi geldi",
        ReleaseCandidateStatus.Expired => "Paket süresi doldu",
        _ => status.ToString()
    };

    public static string StatusClass(ReleaseCandidateStatus status) => status switch
    {
        ReleaseCandidateStatus.Available => "brand",
        ReleaseCandidateStatus.Approved or ReleaseCandidateStatus.Installing => "warn",
        ReleaseCandidateStatus.Installed => "ok",
        ReleaseCandidateStatus.Failed or ReleaseCandidateStatus.RolledBack or ReleaseCandidateStatus.Rejected => "danger",
        _ => "muted"
    };
}
