using IVA.HotelManagement.Infrastructure.Services.Recovery;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Models;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers;

[Authorize, PlatformOwner]
[Route("Platform/Recovery")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PlatformRecoveryController(TenantRecoveryOperator inspector) : Controller
{
    [HttpGet("")]
    public IActionResult Index() => Render(new());

    [HttpGet("Audit/{operationId}")]
    public IActionResult Audit(string operationId)
    {
        if (!inspector.Enabled) return NotFound();
        var result = inspector.ReadAudit(User, operationId);
        if (result.ErrorCode != null) Response.StatusCode = StatusCodes.Status400BadRequest;
        // History remains readable after a rehearsal case has been removed from the allowlist.
        return View("~/Views/Platform/Recovery.cshtml", new PlatformRecoveryViewModel { Result = result });
    }

    [HttpPost("Inspect"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Inspect(string? caseId, bool offlineCopyAcknowledged, CancellationToken ct)
    {
        if (!inspector.Enabled) return NotFound();
        var result = ModelState.IsValid
            ? await inspector.InspectAsync(User, caseId, offlineCopyAcknowledged, ct)
            : new TenantRecoveryOperatorResult("RECOVERY_OPERATOR_INPUT_INVALID", null, null);
        if (result.ErrorCode != null) Response.StatusCode = StatusCodes.Status400BadRequest;
        return Render(new() { CaseId = caseId, OfflineCopyAcknowledged = offlineCopyAcknowledged, Result = result });
    }

    [HttpPost("CompletePendingFinalization"), ValidateAntiForgeryToken]
    public async Task<IActionResult> CompletePendingFinalization(string? caseId, string? approvalToken,
        bool offlineCopyAcknowledged, bool completionAcknowledged, CancellationToken ct)
    {
        if (!inspector.CompletionEnabled) return NotFound();
        var result = ModelState.IsValid
            ? await inspector.CompletePendingFinalizationAsync(User, caseId, approvalToken, offlineCopyAcknowledged, completionAcknowledged, ct)
            : new TenantRecoveryOperatorResult("RECOVERY_OPERATOR_INPUT_INVALID", null, null);
        if (result.ErrorCode != null) Response.StatusCode = StatusCodes.Status400BadRequest;
        return Render(new() { CaseId = caseId, Result = result });
    }

    [HttpPost("CompletePendingRetryArchive"), ValidateAntiForgeryToken]
    public async Task<IActionResult> CompletePendingRetryArchive(string? caseId, string? retryApprovalToken,
        bool offlineCopyAcknowledged, bool completionAcknowledged, CancellationToken ct)
    {
        if (!inspector.RetryCompletionEnabled) return NotFound();
        var result = ModelState.IsValid
            ? await inspector.CompletePendingRetryArchiveAsync(User, caseId, retryApprovalToken, offlineCopyAcknowledged, completionAcknowledged, ct)
            : new TenantRecoveryOperatorResult("RECOVERY_OPERATOR_INPUT_INVALID", null, null);
        if (result.ErrorCode != null) Response.StatusCode = StatusCodes.Status400BadRequest;
        return Render(new() { CaseId = caseId, Result = result });
    }

    [HttpPost("PreparePendingRetryArchive"), ValidateAntiForgeryToken]
    public async Task<IActionResult> PreparePendingRetryArchive(string? caseId, string? retryPreparationToken,
        bool offlineCopyAcknowledged, bool preparationAcknowledged, CancellationToken ct)
    {
        if (!inspector.RetryPreparationEnabled) return NotFound();
        var result = ModelState.IsValid
            ? await inspector.PreparePendingRetryArchiveAsync(User, caseId, retryPreparationToken, offlineCopyAcknowledged, preparationAcknowledged, ct)
            : new TenantRecoveryOperatorResult("RECOVERY_OPERATOR_INPUT_INVALID", null, null);
        if (result.ErrorCode != null) Response.StatusCode = StatusCodes.Status400BadRequest;
        return Render(new() { CaseId = caseId, Result = result });
    }

    private IActionResult Render(PlatformRecoveryViewModel model)
    {
        if (!inspector.Enabled) return NotFound();
        try { model.Cases = inspector.ListCases(User); }
        catch (TenantRecoveryException ex)
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            model.Result = new(ex.Code, null, null);
        }
        return View("~/Views/Platform/Recovery.cshtml", model);
    }
}
