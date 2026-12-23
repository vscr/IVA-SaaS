using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

// Tip; ad, çeviriler ve odalara uygulanan kapasite/nitelik/fiyat varsayılanlarıdır (RoomTypeService). Fiyat yalnız yeni tipte
// bu formda girilir; kayıtlı tipin fiyatı Fiyatlar sayfasında (/Admin/Prices#gecelik) düzenlenir.
// Odalar ayrı kalır: kod, iCal, rezervasyon, açıklama, fotoğraf ve özellikler odaya aittir.
[Authorize(Roles = "Admin,Manager")]
[Route("Admin/[controller]")]
public class RoomTypeController : Controller
{
    private readonly IRoomTypeService _types;

    public RoomTypeController(IRoomTypeService types) => _types = types;

    [HttpGet("")]
    [RequirePermission("rooms.view")]
    public async Task<IActionResult> Index() =>
        View("~/Views/Admin/RoomType/Index.cshtml", await _types.GetAllAsync());

    // Kaydedilemeyen form taslağı (FormDraft): hata Save adresinde değil, formun kendi GET adresinde gösterilir.
    public const string DraftKey = "RoomTypeDraft";
    public const string ErrorsAnchor = "rty-errors";
    public sealed record Draft(RoomTypeEditDto Dto, bool ApplyToAll);

    /// <summary>"Tümüne uygula" anahtarı yalnız fiyat dışı alanları kapsar (fiyat her kayıtta bütün odalara yazılır).</summary>
    public const string ApplyToAllLabel = "Kapasite ve özellikleri seçili tüm odalara uygula";

    [HttpGet("Create")]
    [RequirePermission("rooms.edit")]
    public async Task<IActionResult> Create() =>
        DraftView(0) is { } draft ? await draft : await EditViewAsync((await _types.GetForEditAsync(0))!, false);

    [HttpGet("Edit/{id:int}")]
    [RequirePermission("rooms.edit")]
    public async Task<IActionResult> Edit(int id)
    {
        var dto = await _types.GetForEditAsync(id);
        if (dto == null) return NotFound();
        return DraftView(id) is { } draft ? await draft : await EditViewAsync(dto, false);
    }

    [HttpPost("Save")]
    [RequirePermission("rooms.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Save(RoomTypeEditDto dto, bool applyToAll = false)
    {
        // Fiyatlar sayfası (23.11.2026): kayıtlı tipin formunda fiyat yok; fiyat saklı değerden (formdan gelen yok sayılır).
        dto.KeepStoredPrices = dto.Id != 0;
        if (dto.KeepStoredPrices)
            foreach (var field in new[] { nameof(dto.BasePrice), nameof(dto.BaseGuestCount), nameof(dto.ExtraGuestPrice),
                         nameof(dto.PriceIncludesBreakfast) })
                ModelState.Remove(field);   // gönderilmiş olsa bile okunmayan alanın bağlama hatası kaydı durdurmaz
        if (!ModelState.IsValid) return BackToForm(dto, applyToAll);

        RoomTypeSaveResult result;
        try { result = await _types.SaveAsync(dto, applyToAll); }
        catch (ChannexStagingException ex)
        {
            ModelState.AddModelError(string.Empty, this.ChannelProblem(ex));
            return BackToForm(dto, applyToAll);
        }
        if (!result.Success)
        {
            ModelState.AddModelError(string.Empty, result.Error!);
            return BackToForm(dto, applyToAll);
        }

        var message = $"'{dto.Name.Trim()}' kaydedildi.";
        if (result.UpdatedRooms > 0) message += $" {result.UpdatedRooms} oda tip değerleriyle güncellendi.";
        TempData["SuccessMessage"] = message;
        // Fiyat her zaman bütün odalara yazılır; korunan değerler yalnız kapasite ve özelliklerdedir.
        if (result.KeptRooms is { Count: > 0 } kept)
            TempData["KeptRooms"] = "Kapasite veya özelliklerde farklı değer girildiği için korunan odalar: " + string.Join(", ", kept) +
                                    ". Bu odalara da uygulamak için \"" + ApplyToAllLabel + "\" ile kaydedin.";
        return Redirect($"/Admin/RoomType/Edit/{result.Id}");
    }

    [HttpPost("Delete/{id:int}")]
    [RequirePermission("rooms.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        bool success;
        string? error;
        try { (success, error) = await _types.DeleteAsync(id); }
        catch (ChannexStagingException ex) { (success, error) = (false, this.ChannelProblem(ex)); }
        if (success) TempData["SuccessMessage"] = "Oda tipi silindi; odalar ve değerleri olduğu gibi kaldı.";
        else TempData["ErrorMessage"] = error;
        return Redirect("/Admin/RoomType");
    }

    // Post/Redirect/Get: girilen değerler ve hatalar korunur, F5 formu yeniden göndermez; #rty-errors hata özetini gösterir.
    private IActionResult BackToForm(RoomTypeEditDto dto, bool applyToAll)
    {
        FormDraft.Save(TempData, DraftKey, new Draft(dto, applyToAll), ModelState);
        var path = dto.Id > 0 ? $"/Admin/RoomType/Edit/{dto.Id}" : "/Admin/RoomType/Create";
        return Redirect(path + "#" + ErrorsAnchor);
    }

    // Taslak yalnız aynı tipin formuna uygulanır (başka sekmedeki tipe sızmaz).
    private Task<IActionResult>? DraftView(int id)
    {
        var draft = FormDraft.Take<Draft>(TempData, DraftKey);
        if (draft?.Form.Dto is not { } dto || dto.Id != id) return null;
        draft.ApplyTo(ModelState);
        return EditViewAsync(dto, draft.Form.ApplyToAll);
    }

    private async Task<IActionResult> EditViewAsync(RoomTypeEditDto dto, bool applyToAll)
    {
        ViewBag.RoomChoices = await _types.GetRoomChoicesAsync(dto.Id);
        // Kayıtlı tipte fiyat salt okunur özettir: taslaktaki (formdan gelmeyen) değer değil, saklı değer gösterilir.
        ViewBag.StoredPrices = dto.Id != 0 ? await _types.GetForEditAsync(dto.Id) : null;
        ViewBag.ApplyToAll = applyToAll;
        return View("~/Views/Admin/RoomType/Edit.cshtml", dto);
    }
}
