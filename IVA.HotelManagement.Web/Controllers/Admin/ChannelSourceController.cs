using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Web.Controllers.Admin;

// The hotel picks one OTA source here. Modules and the Channex connection stay on the platform side.
[Authorize(Roles = "Admin")]
[Route("Admin/ChannelSource")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ChannelSourceController(ChannelSourceService sources, ILogger<ChannelSourceController> logger) : Controller
{
    public const string ConnectionProblemMessage = ChannelProblemNotice.Owner;

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var overview = await sources.GetAsync(ct);
        if (!overview.IcalAvailable && !overview.ChannexAvailable) return NotFound();
        return View("~/Views/Admin/ChannelSource/Index.cshtml", overview);
    }

    [HttpPost(""), ValidateAntiForgeryToken]
    public async Task<IActionResult> Change(ChannelSource? source, bool confirmRecords, CancellationToken ct)
    {
        if (source is not { } target)
        {
            TempData["ErrorMessage"] = "Geçerli bir kanal kaynağı seçin.";
            return RedirectToAction(nameof(Index));
        }
        try
        {
            var result = await sources.ChangeAsync(target, confirmRecords, ct);
            if (result.NeedsConfirmation)
                TempData["ErrorMessage"] = $"{result.RecordsLeftBehind} açık kayıt önceki kaynakta kalıyor. Devam etmek için uyarıyı onaylayın.";
            else if (result.Error != null)
                TempData["ErrorMessage"] = result.Error;
            else
                TempData["SuccessMessage"] = result.Message;
            // Teknik ayrıntı (Channex HTTP kodu vb.) panelde gösterilmez: günlüğe yazılır, platform otel detayında görür.
            // OperationalLogFormatter yalnız Reason/ErrorType/Job alanlarını kayda yazar.
            if (result.Detail != null) logger.LogWarning("Channel source change to {Target}: {Reason}", target, result.Detail);
        }
        catch (ChannexStagingException ex)
        {
            // Otel sahibine sade metin; teknik neden yalnız günlükte (platform destek görünümü kendi kaydını gösterir).
            TempData["ErrorMessage"] = ConnectionProblemMessage;
            logger.LogWarning("Channel source change to {Target} failed: {Reason}", target, ex.Message);
        }
        return RedirectToAction(nameof(Index));
    }
}
