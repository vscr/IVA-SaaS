using System.Globalization;
using System.Security.Claims;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers;

[Authorize, PlatformOwner]
[Route("Platform/{id:guid}/Billing")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PlatformBillingController(TenantCatalogService catalog, TenantSubscriptionService subscriptions, PlatformBillingService billing) : Controller
{
    // Refused collection/reversal: Post/Redirect/Get back to the statement (FormDraft). The values and errors are kept,
    // the page is not drawn at /Collect or /Reverse and F5 does not resubmit; #billing-errors shows the error summary.
    public const string DraftKey = "PlatformBillingDraft";
    public const string ErrorsAnchor = "billing-errors";
    public sealed record Draft(PlatformCollectionForm? Collection, PlatformReversalForm? Reversal);

    [HttpGet("")]
    public async Task<IActionResult> Index(Guid id, int page = 1, CancellationToken ct = default)
    {
        var draft = FormDraft.Take<Draft>(TempData, DraftKey);
        if (draft == null) return await PageAsync(id, page, null, null, ct);
        draft.ApplyTo(ModelState);
        return await PageAsync(id, 1, draft.Form.Collection, draft.Form.Reversal, ct);
    }

    [HttpPost("Collect"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Collect(Guid id, PlatformCollectionForm form, CancellationToken ct)
    {
        if (!decimal.TryParse(form.Amount, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out var amount)) ModelState.AddModelError(nameof(form.Amount), "Geçerli tahsilat tutarı girin.");
        if (ModelState.IsValid)
        {
            try
            {
                await billing.CollectAsync(id, new(form.OperationId, form.ExpectedSubscriptionRevision, form.OccurredOn!.Value,
                    amount, form.Currency, form.Method, form.Note), User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "", ct);
                TempData["PlatformMessage"] = "Tahsilat kaydı hazır. Lisans süresi değişmedi.";
                return RedirectToAction(nameof(Index), new { id });
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { ModelState.AddModelError("", ex.Message); }
        }
        return BackToStatement(id, new(form, null));
    }

    [HttpPost("Reverse"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Reverse(Guid id, PlatformReversalForm form, CancellationToken ct)
    {
        if (ModelState.IsValid)
        {
            try
            {
                await billing.ReverseAsync(id, new(form.OperationId, form.EntryId, form.Reason), User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "", ct);
                TempData["PlatformMessage"] = "Tahsilat nedenli ters kayıtla geri alındı. Eski kayıt ve lisans süresi korundu.";
                return RedirectToAction(nameof(Index), new { id });
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { ModelState.AddModelError("", ex.Message); }
        }
        return BackToStatement(id, new(null, form));
    }

    private IActionResult BackToStatement(Guid id, Draft draft)
    {
        FormDraft.Save(TempData, DraftKey, draft, ModelState);
        return Redirect($"/Platform/{id}/Billing#{ErrorsAnchor}");
    }

    private async Task<IActionResult> PageAsync(Guid id, int page, PlatformCollectionForm? submitted, PlatformReversalForm? reversal,
        CancellationToken ct)
    {
        var hotel = await catalog.GetAsync(id, ct);
        if (hotel == null) return NotFound();
        var subscription = await subscriptions.GetAsync(id, ct);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TenantTimeZone.Resolve(hotel.TimeZoneId)).DateTime);
        return View("~/Views/Platform/Billing.cshtml", new PlatformBillingViewModel
        {
            HotelId = id, HotelName = hotel.Name, TimeZoneId = hotel.TimeZoneId, Subscription = subscription, Today = today,
            Statement = await billing.StatementAsync(id, page, ct), Form = submitted ?? new() { OccurredOn = today, ExpectedSubscriptionRevision = subscription?.Revision ?? 0 },
            Reversal = reversal
        });
    }
}
