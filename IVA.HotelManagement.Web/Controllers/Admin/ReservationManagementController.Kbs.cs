using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Web.Helpers;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

// Günlük KBS ekranı (14.11.2026): bekleyen işler, oda kartından konaklayan ekleme, önizlemeli toplu bildirim. Ekranın
// kuralları KbsDailyBoard'da; bu dosya sayfayı kurar, gönderir ve kayıttan sonra kullanıcıyı aynı karta döndürür.
// Rezervasyon oluşturma/fiyat kodu ana dosyada kalır (eşzamanlı çalışmayla çakışmasın diye ayrı dosya).
public partial class ReservationManagementController
{
    public const string KbsDailyPath = "/Admin/ReservationManagement/KbsDaily";

    private async Task<(KbsDailyBoard Board, KbsSettings Settings)> LoadKbsBoardAsync(DateTime today, bool canEdit)
    {
        var items = await GuestService.GetDailyAsync(today);
        var guestMap = new Dictionary<int, IReadOnlyList<ReservationGuestDto>>();
        foreach (var it in items)
            guestMap[it.Id] = await GuestService.GetByReservationAsync(it.Id);
        var settings = await HttpContext.RequestServices.GetRequiredService<IKbsSettingsStore>().GetAsync();
        var board = KbsDailyBoard.Build(items, guestMap, today, settings.IsReady, canEdit,
            IVA.HotelManagement.Application.Services.ReservationGuestService.ExtraGuestAllowance);
        return (board, settings);
    }

    private async Task<IActionResult> KbsDailyPageAsync(string? filter, int? add)
    {
        var today = HotelClock.Today(HttpContext);
        var canEdit = await CanAsync("reservations.edit");
        var (board, settings) = await LoadKbsBoardAsync(today, canEdit);

        // Henüz konaklayanı olmayan rezervasyonda misafirin rezervasyonda verdiği kimlik no forma hazır gelir.
        ViewBag.IdentityPrefill = await GuestService.GetIdentityNumbersAsync(
            board.Cards.Where(c => c.Registered == 0).Select(c => c.Id).ToList());
        ViewBag.CanEdit = canEdit;
        ViewBag.KbsEnabled = board.KbsEnabled;
        ViewBag.KbsUnreadable = settings.Unreadable;
        ViewBag.KbsAutoNotify = settings.AutoNotify;
        ViewBag.CanEditSettings = await CanAsync("settings.edit");
        ViewBag.OcrEnabled = await OcrAvailableAsync();
        ViewBag.Today = today;
        ViewBag.Filter = KbsDailyBoard.NormalizeFilter(filter);
        // Ekleme formu yalnız seçilen oda kartında açılır (JavaScript'siz de: ?add={id}).
        ViewBag.AddTarget = add is { } id && board.Find(id) is { CanAdd: true } ? id : (int?)null;

        return View("~/Views/Admin/Reservations/KbsDaily.cshtml", board);
    }

    /// <summary>
    /// Kayıttan sonra dönülecek adres. Günlük KBS'den gelindiyse filtre korunur, kartın çapası (#res-{id}) eklenir; ekleme formu
    /// açık kalacaksa ?add={id}. Başka yerel sayfadan gelindiyse oraya; yerel olmayan adres yok sayılır.
    /// </summary>
    public static string KbsReturnUrl(string? returnUrl, int? cardId, bool openAdd, Func<string, bool> isLocal)
    {
        string? filter = null;
        if (!string.IsNullOrEmpty(returnUrl) && isLocal(returnUrl))
        {
            var cut = returnUrl.IndexOfAny(['?', '#']);
            var path = cut < 0 ? returnUrl : returnUrl[..cut];
            if (!string.Equals(path.TrimEnd('/'), KbsDailyPath, StringComparison.OrdinalIgnoreCase)) return returnUrl;
            var hash = returnUrl.IndexOf('#');
            var query = cut >= 0 && returnUrl[cut] == '?' ? returnUrl[(cut + 1)..(hash < 0 ? returnUrl.Length : hash)] : "";
            foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = pair.Split('=', 2);
                if (parts.Length == 2 && parts[0].Equals("filter", StringComparison.OrdinalIgnoreCase))
                    filter = KbsDailyBoard.NormalizeFilter(Uri.UnescapeDataString(parts[1]));
            }
        }
        var args = new List<string>();
        if (filter != null) args.Add("filter=" + filter);
        if (openAdd && cardId is > 0) args.Add("add=" + cardId);
        var url = KbsDailyPath + (args.Count > 0 ? "?" + string.Join("&", args) : "");
        return cardId is > 0 ? url + "#res-" + cardId : url;
    }

    private IActionResult KbsReturn(string? returnUrl, int? cardId, bool openAdd = false) =>
        LocalRedirect(KbsReturnUrl(returnUrl, cardId, openAdd, url => Url.IsLocalUrl(url)));

    /// <summary>Eklenen konaklayandan sonra: "Oda 102: 2 kişiden 1'i eklendi." ve form açık kalsın mı (eksik kişi varsa).</summary>
    private async Task<(string Message, bool StillMissing)> GuestAddedAsync(int reservationId)
    {
        var row = (await GuestService.GetDailyAsync(HotelClock.Today(HttpContext))).FirstOrDefault(r => r.Id == reservationId);
        if (row == null) return ("Konaklayan eklendi.", false);
        var registered = (await GuestService.GetByReservationAsync(reservationId)).Count;
        return (KbsText.GuestAdded(row.RoomCode, row.GuestCount, registered), registered < row.GuestCount);
    }

    // Kart ve toplu bildirim: ekranda gösterilen konaklayanlar (guestIds) gönderilir; o an kurala uymayan atlanır. Sonuç kısa
    // bildirimdir; her kartın kendi durumu (bildirildi / gönderilemedi + ne yapılacağı) kayıtlı alanlardan çizilir.
    [HttpPost("Guest/KbsSend")]
    [RequirePermission("reservations.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SendKbsGuests(KbsOperation op, int[]? guestIds, int? cardId, string? returnUrl)
    {
        if (op is not (KbsOperation.Entry or KbsOperation.Exit)) return BadRequest();
        var requested = (guestIds ?? []).Distinct().ToList();
        var (board, _) = await LoadKbsBoardAsync(HotelClock.Today(HttpContext), canEdit: true);
        var targets = board.Targets(op, requested);

        var outcomes = new List<(string Room, KbsServiceResult Result)>();
        foreach (var (card, guest) in targets)
        {
            var result = op == KbsOperation.Entry
                ? await Kbs.SendEntryAsync(guest.Id, HttpContext.RequestAborted)
                : await Kbs.SendExitAsync(guest.Id, HttpContext.RequestAborted);
            outcomes.Add((card.Room, result));
        }
        var (key, text) = KbsText.SendSummary(op, outcomes, skippedBefore: requested.Count > 0 && targets.Count < requested.Count ? requested.Count - targets.Count : 0);
        if (requested.Count == 0) (key, text) = ("WarningMessage", "Gönderilecek kişi seçilmedi.");
        TempData[key] = text;
        return KbsReturn(returnUrl, cardId);
    }
}
