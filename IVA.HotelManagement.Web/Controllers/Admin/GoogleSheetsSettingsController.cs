using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services.GoogleSheets;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

[Authorize(Roles = "Admin")]
[Route("Admin/GoogleSheetsSettings")]
public sealed class GoogleSheetsSettingsController(ISiteSettingService settings, TenantGoogleSheetsCredentialStore credentials,
    GoogleSheetsSyncService sync) : Controller
{
    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewData["ActiveMenu"] = "GoogleSheetsSettings";
        ViewBag.Settings = await settings.GetAllAsync();
        ViewBag.CredentialInfo = await credentials.InfoAsync(ct);
        ViewBag.DisabledReason = await sync.DisabledReasonAsync(ct);
        return View("~/Views/Admin/GoogleSheetsSettings/Index.cshtml");
    }

    [HttpPost("Save"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Save(bool enabled, string? spreadsheetId, string? expensesTabName,
        int intervalMinutes = 15, int pastMonthsToSync = 1, int futureMonthsToSync = 6, int expensesMinYear = 2026)
    {
        if ((spreadsheetId?.Length ?? 0) > 200 || (expensesTabName?.Length ?? 0) > 200)
        { TempData["ErrorMessage"] = "Tablo Id'si veya sekme adı çok uzun."; return Back("sheetsConfig"); }
        await settings.SetValueAsync(GoogleSheetsSettingKeys.SyncEnabled, enabled ? "true" : "false");
        await settings.SetValueAsync(GoogleSheetsSettingKeys.SpreadsheetId, spreadsheetId?.Trim() ?? "");
        await settings.SetValueAsync(GoogleSheetsSettingKeys.ExpensesTabName,
            string.IsNullOrWhiteSpace(expensesTabName) ? GoogleSheetsSettingKeys.DefaultExpensesTabName : expensesTabName.Trim());
        await settings.SetValueAsync(GoogleSheetsSettingKeys.SyncIntervalMinutes, Math.Clamp(intervalMinutes, 5, 1440).ToString());
        await settings.SetValueAsync(GoogleSheetsSettingKeys.PastMonthsToSync, Math.Clamp(pastMonthsToSync, 0, 24).ToString());
        await settings.SetValueAsync(GoogleSheetsSettingKeys.FutureMonthsToSync, Math.Clamp(futureMonthsToSync, 1, 24).ToString());
        await settings.SetValueAsync(GoogleSheetsSettingKeys.ExpensesMinDate, Math.Clamp(expensesMinYear, 2000, 2100) + "-01-01");
        TempData["SuccessMessage"] = "Google Sheets ayarları kaydedildi.";
        return Back("sheetsConfig");
    }

    [HttpPost("SaveCredentials"), ValidateAntiForgeryToken, RequestSizeLimit(65536)]
    public async Task<IActionResult> SaveCredentials(string? credentialJson, IFormFile? file, CancellationToken ct)
    {
        try
        {
            if (file != null)
            {
                if (file.Length is <= 0 or > TenantGoogleSheetsCredentialStore.MaxJsonLength)
                    throw new InvalidOperationException(TenantGoogleSheetsCredentialStore.Invalid);
                using var reader = new StreamReader(file.OpenReadStream());
                credentialJson = await reader.ReadToEndAsync(ct);
            }
            await credentials.SaveAsync(credentialJson ?? "", ct);
            TempData["SuccessMessage"] = "Servis hesabı kaydedildi.";
        }
        catch (InvalidOperationException) { TempData["ErrorMessage"] = "Geçerli bir servis hesabı JSON'u girin; özel anahtar okunamadı."; }
        return Back("sheetsCredentials");
    }

    [HttpPost("DeleteCredentials"), ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteCredentials(CancellationToken ct)
    {
        await credentials.RemoveAsync(ct);
        TempData["SuccessMessage"] = "Servis hesabı silindi.";
        return Back("sheetsCredentials");
    }

    [HttpPost("SyncNow"), ValidateAntiForgeryToken]
    public async Task<IActionResult> SyncNow(CancellationToken ct)
    {
        var status = await sync.SyncNowAsync(ct);
        TempData[status.Error == null ? "SuccessMessage" : "ErrorMessage"] = status.Error ?? "Senkron tamamlandı; sonuç aşağıda.";
        return Back("sheetsStatus");
    }
    private RedirectResult Back(string anchor) => Redirect("/Admin/GoogleSheetsSettings#" + anchor);
}
