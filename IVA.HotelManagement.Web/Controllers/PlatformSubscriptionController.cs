using System.Globalization;
using System.Security.Claims;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers;

[Authorize, PlatformOwner]
[Route("Platform/{id:guid}/Subscription")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PlatformSubscriptionController(TenantCatalogService catalog, TenantSubscriptionService subscriptions) : Controller
{
    [HttpGet("")]
    public async Task<IActionResult> Index(Guid id, CancellationToken ct)
    {
        var model = await ModelAsync(id, null, ct);
        return model == null ? NotFound() : View("~/Views/Platform/Subscription.cshtml", model);
    }

    [HttpPost(""), ValidateAntiForgeryToken]
    public async Task<IActionResult> Save(Guid id, PlatformSubscriptionForm form, CancellationToken ct)
    {
        if (!decimal.TryParse(form.Fee, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out var fee)) ModelState.AddModelError(nameof(form.Fee), "Geçerli dönem ücreti girin.");
        if (ModelState.IsValid)
        {
            try
            {
                await subscriptions.UpdateAsync(id, new(form.PeriodStart!.Value, form.PeriodEnd!.Value,
                    fee, form.State, form.ExpectedRevision, form.Reason), User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "", ct);
                TempData["PlatformMessage"] = "Lisans ve değişiklik geçmişi kaydedildi. Bu kayıt bir tahsilat değildir.";
                return RedirectToAction(nameof(Index), new { id });
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            { ModelState.AddModelError("", ex.Message); }
        }
        var model = await ModelAsync(id, form, ct);
        return model == null ? NotFound() : View("~/Views/Platform/Subscription.cshtml", model);
    }

    private async Task<PlatformSubscriptionViewModel?> ModelAsync(Guid id, PlatformSubscriptionForm? submitted, CancellationToken ct)
    {
        var tenant = await catalog.GetAsync(id, ct);
        if (tenant == null) return null;
        var subscription = await subscriptions.GetAsync(id, ct);
        return new()
        {
            TenantId = id, TenantName = tenant.Name, TimeZoneId = tenant.TimeZoneId,
            Current = subscription,
            Today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TenantTimeZone.Resolve(tenant.TimeZoneId)).DateTime),
            Status = await subscriptions.GetStatusAsync(id, ct), History = await subscriptions.HistoryAsync(id, ct),
            Form = submitted ?? new PlatformSubscriptionForm
            {
                PeriodStart = subscription?.PeriodStart, PeriodEnd = subscription?.PeriodEnd,
                Fee = subscription?.Fee.ToString("0.00", CultureInfo.InvariantCulture) ?? "",
                State = subscription?.State ?? Core.Entities.SubscriptionState.Active, ExpectedRevision = subscription?.Revision ?? 0
            }
        };
    }
}
