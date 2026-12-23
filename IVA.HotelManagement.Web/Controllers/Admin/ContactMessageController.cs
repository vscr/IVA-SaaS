using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

// Sitedeki iletişim formundan gelen mesajlar (Heritage "Misafir Mesajları"). Rezervasyonları görebilen
// Admin/Manager görür, düzenleyebilen işaretler/siler; ön büro (Staff) kişisel veriye erişmez.
// Tüm sorgular tenant filtresinden geçer: başka otelin mesaj kimliği 404 döner.
[Authorize(Roles = "Admin,Manager")]
[RequirePermission("reservations.view")]
[Route("Admin/[controller]")]
public class ContactMessageController : Controller
{
    // Sayfalı liste (20'şer). filter=unread yalnız okunmamışlar. Okundu/sil işlemleri aynı sayfa ve
    // filtreye döner; son sayfanın son mesajı silinince servis bir önceki sayfayı verir.
    public const int PageSize = 20;

    private readonly IContactMessageService _messages;

    public ContactMessageController(IContactMessageService messages)
    {
        _messages = messages;
    }

    [HttpGet("")]
    [HttpGet("Index")]
    public async Task<IActionResult> Index(int page = 1, string? filter = null)
    {
        var unreadOnly = IsUnreadFilter(filter);
        ViewBag.Filter = unreadOnly ? "unread" : "all";
        ViewBag.UnreadCount = await _messages.CountUnreadAsync();
        return View("~/Views/Admin/ContactMessages/Index.cshtml", await _messages.GetPageAsync(page, PageSize, unreadOnly));
    }

    // Üst çubuktaki mesaj kutusunun periyodik yenilemesi (Heritage'daki SignalR yerine yoklama).
    [HttpGet("Inbox")]
    public async Task<IActionResult> Inbox()
    {
        Response.Headers.CacheControl = "no-store";
        return Json(await _messages.GetInboxAsync());
    }

    [HttpPost("SetRead/{id:int}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("reservations.edit")]
    public async Task<IActionResult> SetRead(int id, bool isRead, int page = 1, string? filter = null)
    {
        await _messages.SetReadAsync(id, isRead);
        return Redirect(ListUrl(page, filter));
    }

    // Okuma yan etkisizdir. İstemci içeriği gösterdikten sonra ayrı, CSRF korumalı POST yapar.
    [HttpGet("Details/{id:int}")]
    public async Task<IActionResult> Details(int id)
    {
        var message = await _messages.GetByIdAsync(id);
        if (message == null) return NotFound();
        Response.Headers.CacheControl = "no-store";
        return Json(new
        {
            message.Id, message.Name, message.Email, message.Phone, message.Message,
            message.Language, CreatedAt = DateTime.SpecifyKind(message.CreatedAt, DateTimeKind.Utc), message.IsRead
        });
    }

    [HttpPost("MarkRead/{id:int}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("reservations.edit")]
    public async Task<IActionResult> MarkRead(int id)
    {
        if (!await _messages.SetReadAsync(id, true)) return NotFound();
        return Json(new { success = true, snapshot = await _messages.GetInboxAsync() });
    }

    [HttpPost("Delete/{id:int}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("reservations.edit")]
    public async Task<IActionResult> Delete(int id, int page = 1, string? filter = null)
    {
        if (await _messages.DeleteAsync(id))
            TempData["SuccessMessage"] = "Mesaj silindi.";
        return Redirect(ListUrl(page, filter));
    }

    private static bool IsUnreadFilter(string? filter) => string.Equals(filter, "unread", StringComparison.OrdinalIgnoreCase);

    /// <summary>Liste adresi; yalnız bilinen değerler (açık yönlendirme yok).</summary>
    public static string ListUrl(int page, string? filter)
    {
        var query = new List<string>();
        if (page > 1) query.Add("page=" + page);
        if (IsUnreadFilter(filter)) query.Add("filter=unread");
        return "/Admin/ContactMessage" + (query.Count > 0 ? "?" + string.Join("&", query) : "");
    }
}
