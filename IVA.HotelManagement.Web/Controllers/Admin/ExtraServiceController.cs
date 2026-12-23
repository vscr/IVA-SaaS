using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

[Authorize(Roles = "Admin,Manager")]
[RequireModule(ModuleKeys.ExtraServices)]
[Route("Admin/[controller]")]
public class ExtraServiceController : Controller
{
    private readonly IExtraServiceService _extraServiceService;
    private readonly IRoomService _roomService;

    public ExtraServiceController(IExtraServiceService extraServiceService, IRoomService roomService)
    {
        _extraServiceService = extraServiceService;
        _roomService = roomService;
    }

    [HttpGet("")]
    [RequirePermission("extraservices.view")]
    public async Task<IActionResult> Index(string? returnUrl = null)
    {
        SetReturnUrl(returnUrl);
        var services = await _extraServiceService.GetAllAsync();
        return View("~/Views/Admin/ExtraService/Index.cshtml", services);
    }

    /// <summary>Oluştururken isteğe bağlı fiyat ve oda seçimi (14.11.2026). Hizmetin kendi varsayılan fiyatı yoktur
    /// (veri modeli fiyatı oda satırında, RoomExtraService.Price tutar): fiyat yazılırsa hizmet seçilen odalara bu fiyatla
    /// eklenir; boşsa eskisi gibi odasız oluşur. "Tüm odalar" bugünkü odalardır, sonra eklenen oda kendiliğinden almaz.</summary>
    public sealed record Offer(string? Price, string Rooms, IReadOnlySet<int> RoomIds)
    {
        public const string All = "all", Selected = "selected";
        public static readonly Offer Empty = new(null, All, new HashSet<int>());
    }

    public const string OfferPriceKey = "OfferPrice", OfferRoomsKey = "OfferRooms";

    [HttpGet("Create")]
    [RequirePermission("extraservices.edit")]
    public async Task<IActionResult> Create(string? returnUrl = null)
    {
        SetReturnUrl(returnUrl);
        var dto = new ExtraServiceDto { IsActive = true, SortOrder = 0 };
        EnsureTranslations(dto);
        return await CreateView(dto, Offer.Empty);
    }

    [HttpPost("Create")]
    [ValidateAntiForgeryToken]
    [RequirePermission("extraservices.edit")]
    public async Task<IActionResult> Create(ExtraServiceDto dto, string? offerPrice = null, string? offerRooms = null,
        int[]? offerRoomIds = null, string? returnUrl = null)
    {
        SetReturnUrl(returnUrl);
        EnsureTranslations(dto);
        var offer = new Offer(offerPrice?.Trim(), offerRooms == Offer.Selected ? Offer.Selected : Offer.All,
            (offerRoomIds ?? []).ToHashSet());
        var rooms = (await _roomService.GetAllRoomsAsync()).Select(r => r.Id).ToList();

        // Fiyat boşsa oda atanmaz (eskisi gibi). Oda seçilip fiyat unutulduysa alanda söylenir.
        IReadOnlyCollection<int> targetRooms = [];
        decimal price = 0;
        if (string.IsNullOrEmpty(offer.Price))
        {
            if (offer.Rooms == Offer.Selected && offer.RoomIds.Count > 0)
                ModelState.AddModelError(OfferPriceKey, "Seçtiğiniz odalarda sunmak için fiyat yazın (ücretsizse 0).");
        }
        else if (!ExtraServicePrice.TryParse(offer.Price, out price))
            ModelState.AddModelError(OfferPriceKey, ExtraServicePrice.Error);
        else if (!dto.IsActive)
            ModelState.AddModelError(OfferPriceKey, "Pasif ek hizmet odalarda sunulmaz. Aktif bırakın ya da fiyatı boş bırakın.");
        else if (offer.Rooms == Offer.All)
            targetRooms = rooms;
        else if (offer.RoomIds.Count == 0)
            ModelState.AddModelError(OfferRoomsKey, "En az bir oda seçin ya da Tüm odalar'ı işaretleyin.");
        else if (!offer.RoomIds.IsSubsetOf(rooms))
            ModelState.AddModelError(OfferRoomsKey, "Seçilen odalardan biri bulunamadı. Sayfayı yenileyip tekrar seçin.");
        else
            targetRooms = offer.RoomIds.ToList();

        if (!ModelState.IsValid)
            return await CreateView(dto, offer);

        int newId;
        try { newId = await _extraServiceService.CreateAsync(dto, targetRooms, price); }
        catch (KeyNotFoundException)
        {
            ModelState.AddModelError(OfferRoomsKey, "Seçilen odalardan biri bulunamadı. Sayfayı yenileyip tekrar seçin.");
            return await CreateView(dto, offer);
        }
        catch (ArgumentException ex)
        {
            ModelState.AddModelError(OfferPriceKey, ex.Message);
            return await CreateView(dto, offer);
        }
        catch (ChannexStagingException ex)
        {
            ModelState.AddModelError(string.Empty, this.ChannelProblem(ex));
            Response.StatusCode = StatusCodes.Status409Conflict;
            return await CreateView(dto, offer);
        }
        TempData["SuccessMessage"] = CreatedMessage(DisplayName(dto), targetRooms.Count, rooms.Count);
        return BackToRow(newId, returnUrl);
    }

    public static string CreatedMessage(string name, int offeredRooms, int allRooms) => offeredRooms switch
    {
        0 => $"\"{name}\" ek hizmeti eklendi.",
        _ when offeredRooms == allRooms && allRooms > 1 => $"\"{name}\" ek hizmeti eklendi; tüm odalarda sunuluyor.",
        _ => $"\"{name}\" ek hizmeti eklendi; {offeredRooms} odada sunuluyor."
    };

    private async Task<IActionResult> CreateView(ExtraServiceDto dto, Offer offer)
    {
        ViewBag.Rooms = (await _roomService.GetAllRoomsAsync())
            .OrderBy(r => r.RoomTypeSortOrder).ThenBy(r => r.RoomCode, StringComparer.CurrentCultureIgnoreCase).ToList();
        ViewBag.Offer = offer;
        return View("~/Views/Admin/ExtraService/Create.cshtml", dto);
    }

    [HttpGet("Edit/{id}")]
    [RequirePermission("extraservices.edit")]
    public async Task<IActionResult> Edit(int id, string? returnUrl = null)
    {
        SetReturnUrl(returnUrl);
        var dto = await _extraServiceService.GetByIdAsync(id);
        if (dto == null) return NotFound();
        EnsureTranslations(dto);
        return View("~/Views/Admin/ExtraService/Edit.cshtml", dto);
    }

    [HttpPost("Edit/{id}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("extraservices.edit")]
    public async Task<IActionResult> Edit(int id, ExtraServiceDto dto, string? returnUrl = null)
    {
        SetReturnUrl(returnUrl);
        var before = await _extraServiceService.GetByIdAsync(id);
        if (before == null) return NotFound();
        dto.Id = id;
        EnsureTranslations(dto);
        if (!ModelState.IsValid)
            return View("~/Views/Admin/ExtraService/Edit.cshtml", dto);
        await _extraServiceService.UpdateAsync(dto);
        var name = DisplayName(dto);
        TempData["SuccessMessage"] = (before.IsActive, dto.IsActive) switch
        {
            (true, false) => $"\"{name}\" ek hizmeti pasife alındı.",
            (false, true) => $"\"{name}\" ek hizmeti aktif edildi.",
            _ => $"\"{name}\" ek hizmeti kaydedildi."
        };
        return BackToRow(id, returnUrl);
    }

    [HttpPost("Delete/{id}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("extraservices.edit")]
    public async Task<IActionResult> Delete(int id, string? returnUrl = null)
    {
        var existing = await _extraServiceService.GetByIdAsync(id);
        var result = await _extraServiceService.DeleteAsync(id);
        if (result.Found && !result.Deleted)
        {
            // Fiyat testi H4: rezervasyonda kullanılmış hizmet silinmez (500 yerine açıklama); satırda "Pasife al" sunulur.
            TempData["WarningMessage"] = InUseMessage(result.ReservationCount);
            TempData[InUseKey] = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            TempData[InUseCountKey] = result.ReservationCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return BackToRow(id, returnUrl);
        }
        TempData["SuccessMessage"] = existing == null ? "Ek hizmet silindi." : $"\"{DisplayName(existing)}\" ek hizmeti silindi.";
        return RedirectToAction(nameof(Index), new { returnUrl = SafeReturnUrl(returnUrl) });
    }

    public const string InUseKey = "ExtraServiceInUse", InUseCountKey = "ExtraServiceInUseCount";

    public static string InUseMessage(int reservations) =>
        $"Bu hizmet {reservations} rezervasyonda kullanıldığı için silinemez; misafire gösterilmemesi için pasife alın.";

    /// <summary>Hizmeti pasife alır (silinemeyen hizmet için önerilen yol): misafire gösterilmez, rezervasyon geçmişi kalır.</summary>
    [HttpPost("Deactivate/{id}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("extraservices.edit")]
    public async Task<IActionResult> Deactivate(int id, string? returnUrl = null)
    {
        var existing = await _extraServiceService.GetByIdAsync(id);
        if (existing == null || !await _extraServiceService.DeactivateAsync(id)) return NotFound();
        TempData["SuccessMessage"] = $"\"{DisplayName(existing)}\" ek hizmeti pasife alındı.";
        return BackToRow(id, returnUrl);
    }

    // Oluşturma/düzenleme listeye döner; liste ilgili satıra (#es-{id}) iner ve satır kısa süre vurgulanır.
    private RedirectToActionResult BackToRow(int id, string? returnUrl) =>
        RedirectToAction(nameof(Index), null, new { returnUrl = SafeReturnUrl(returnUrl) }, RowId(id));

    public static string RowId(int id) => "es-" + id;

    private static string DisplayName(ExtraServiceDto dto)
    {
        var tr = dto.Translations.FirstOrDefault(t => string.Equals(t.LanguageCode, "tr", StringComparison.OrdinalIgnoreCase))?.Name;
        var name = (string.IsNullOrWhiteSpace(tr) ? dto.Name : tr)?.Trim();
        return string.IsNullOrEmpty(name) ? "Ek hizmet" : name;
    }

    [HttpGet("RoomAssign/{roomId}")]
    [RequirePermission("extraservices.edit")]
    public async Task<IActionResult> RoomAssign(int roomId)
    {
        var room = await _roomService.GetRoomDetailAsync(roomId);
        if (room == null) return NotFound();
        var allServices = await _extraServiceService.GetAllAsync();
        var assigned = await _extraServiceService.GetByRoomIdAsync(roomId);
        ViewBag.RoomId = roomId;
        ViewBag.RoomCode = room?.RoomCode ?? roomId.ToString();
        ViewBag.AllServices = allServices;
        ViewBag.Assigned = assigned;
        return View("~/Views/Admin/ExtraService/RoomAssign.cshtml");
    }

    [HttpPost("RoomAssign/{roomId}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("extraservices.edit")]
    public async Task<IActionResult> RoomAssign(int roomId, int extraServiceId, string? price)
    {
        if (await _roomService.GetByIdAsync(roomId) == null) return NotFound();
        if (!ExtraServicePrice.TryParse(price, out var amount) || !ModelState.IsValid)
            return await AssignmentError(roomId, ExtraServicePrice.Error);
        try { await _extraServiceService.AssignToRoomAsync(roomId, extraServiceId, amount); }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (ArgumentException ex) { return await AssignmentError(roomId, ex.Message); }
        catch (ChannexStagingException ex) { return await AssignmentError(roomId, this.ChannelProblem(ex), StatusCodes.Status409Conflict); }
        TempData["SuccessMessage"] = "Ek hizmet odaya atandı.";
        return RedirectToAction(nameof(RoomAssign), new { roomId });
    }

    [HttpPost("RoomAssignUpdate")]
    [ValidateAntiForgeryToken]
    [RequirePermission("extraservices.edit")]
    public async Task<IActionResult> RoomAssignUpdate(int roomExtraServiceId, string? price, int roomId)
    {
        if (await _roomService.GetByIdAsync(roomId) == null ||
            !(await _extraServiceService.GetByRoomIdAsync(roomId)).Any(x => x.Id == roomExtraServiceId)) return NotFound();
        if (!ExtraServicePrice.TryParse(price, out var amount) || !ModelState.IsValid)
            return await AssignmentError(roomId, ExtraServicePrice.Error);
        try { await _extraServiceService.UpdateRoomAssignmentAsync(roomExtraServiceId, amount); }
        catch (ChannexStagingException ex) { return await AssignmentError(roomId, this.ChannelProblem(ex), StatusCodes.Status409Conflict); }
        TempData["SuccessMessage"] = "Ek hizmetin bu odadaki fiyatı güncellendi.";
        return RedirectToAction(nameof(RoomAssign), new { roomId });
    }

    [HttpPost("RoomAssignRemove")]
    [ValidateAntiForgeryToken]
    [RequirePermission("extraservices.edit")]
    public async Task<IActionResult> RoomAssignRemove(int roomExtraServiceId, int roomId)
    {
        if (!ModelState.IsValid) return BadRequest();
        if (await _roomService.GetByIdAsync(roomId) == null ||
            !(await _extraServiceService.GetByRoomIdAsync(roomId)).Any(x => x.Id == roomExtraServiceId)) return NotFound();
        try { await _extraServiceService.RemoveFromRoomAsync(roomExtraServiceId); }
        catch (ChannexStagingException ex) { return await AssignmentError(roomId, this.ChannelProblem(ex), StatusCodes.Status409Conflict); }
        TempData["SuccessMessage"] = "Ek hizmet odadan kaldırıldı.";
        return RedirectToAction(nameof(RoomAssign), new { roomId });
    }

    private async Task<IActionResult> AssignmentError(int roomId, string message, int status = StatusCodes.Status400BadRequest)
    {
        ModelState.AddModelError(string.Empty, message);
        Response.StatusCode = status;
        return await RoomAssign(roomId);
    }

    private static string? SafeReturnUrl(string? url) => string.IsNullOrEmpty(url) ? null : AdminPwaLink.Normalize(url);

    private void SetReturnUrl(string? url)
    {
        ViewBag.ReturnUrl = SafeReturnUrl(url);
        ViewBag.ListUrl = Url.Action(nameof(Index), new { returnUrl = SafeReturnUrl(url) });
    }

    private static void EnsureTranslations(ExtraServiceDto dto)
    {
        EnsureTranslation(dto, "tr", dto.Name, dto.Description);
        EnsureTranslation(dto, "en", "", null);
        EnsureTranslation(dto, "ar", "", null);
    }

    private static void EnsureTranslation(ExtraServiceDto dto, string languageCode,
        string? fallbackName = null, string? fallbackDescription = null)
    {
        var existing = dto.Translations
            .FirstOrDefault(x => string.Equals(x.LanguageCode, languageCode, StringComparison.OrdinalIgnoreCase));

        if (existing == null)
        {
            dto.Translations.Add(new ExtraServiceTranslationDto
            {
                LanguageCode = languageCode,
                Name = fallbackName ?? string.Empty,
                Description = fallbackDescription
            });
        }
        else
        {
            existing.LanguageCode = languageCode;
            if (string.IsNullOrWhiteSpace(existing.Name) && !string.IsNullOrWhiteSpace(fallbackName))
                existing.Name = fallbackName;
            if (string.IsNullOrWhiteSpace(existing.Description) && !string.IsNullOrWhiteSpace(fallbackDescription))
                existing.Description = fallbackDescription;
        }

        dto.Translations = dto.Translations
            .OrderBy(x => x.LanguageCode == "tr" ? 1 : x.LanguageCode == "en" ? 2 : x.LanguageCode == "ar" ? 3 : 99)
            .ToList();
    }
}
