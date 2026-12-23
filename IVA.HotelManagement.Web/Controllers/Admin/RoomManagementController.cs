using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Application.Services;
using System.Globalization;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Mvc.Rendering;

namespace IVA.HotelManagement.Web.Controllers.Admin;

[Authorize(Roles = "Admin,Manager")]
[Route("Admin/[controller]")]
public class RoomManagementController : Controller
{
    private readonly IRoomService _roomService;
    private readonly IRoomPricingService _pricingService;
    private readonly IRoomImageService _imageService;
    private readonly IRoomTypeService _roomTypes;
    private readonly RoomFormService _forms;
    private readonly IPermissionService _permissions;
    private readonly IModuleService _modules;

    public RoomManagementController(IRoomService roomService, IRoomPricingService pricingService, IRoomImageService imageService, IRoomTypeService roomTypes, RoomFormService forms, IPermissionService permissions, IModuleService modules)
    {
        _roomService = roomService;
        _pricingService = pricingService;
        _imageService = imageService;
        _roomTypes = roomTypes;
        _forms = forms;
        _permissions = permissions;
        _modules = modules;
    }

    [HttpGet("")]
    [RequirePermission("rooms.view")]
    public async Task<IActionResult> Index()
    {
        var rooms = await _roomService.GetAllRoomsAsync();
        return View("~/Views/Admin/RoomManagement/Index.cshtml", rooms);
    }

    [HttpGet("Create")]
    [RequirePermission("rooms.create")]
    public async Task<IActionResult> Create()
    {
        await LoadRoomTypesAsync();
        var dto = new RoomListDto
        {
            Capacity = 2,
            BaseGuestCount = 2,
            BasePrice = 0,
            IsActive = true
        };
        dto.Options = await _forms.ChoicesAsync(null);
        dto.Options.EditExtras = ViewData["CanEditRoomExtras"] is true;
        return View("~/Views/Admin/RoomManagement/Create.cshtml", dto);
    }

    [HttpPost("Create")]
    [RequirePermission("rooms.create")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(RoomListDto dto)
    {
        await LoadRoomTypesAsync();
        if (!ModelState.IsValid)
        {
            dto.Options = await _forms.ChoicesAsync(null, dto.Options);
            return View("~/Views/Admin/RoomManagement/Create.cshtml", dto);
        }

        bool success;
        string? error;
        try { (success, error, _) = await _forms.SaveAsync(dto, true, ViewData["CanEditRoomExtras"] is true); }
        catch (ChannexStagingException ex)
        {
            ModelState.AddModelError(string.Empty, this.ChannelProblem(ex));
            dto.Options = await _forms.ChoicesAsync(null, dto.Options);
            return View("~/Views/Admin/RoomManagement/Create.cshtml", dto);
        }

        if (!success)
        {
            ModelState.AddModelError(string.Empty, error!);
            dto.Options = await _forms.ChoicesAsync(null, dto.Options);
            return View("~/Views/Admin/RoomManagement/Create.cshtml", dto);
        }

        TempData["SuccessMessage"] = $"'{dto.Name}' başarıyla oluşturuldu.";
        return RedirectToAction(nameof(Index));
    }

    [HttpGet("Edit/{id}")]
    [RequirePermission("rooms.edit")]
    public async Task<IActionResult> Edit(int id)
    {
        await LoadRoomTypesAsync();
        var dto = await _forms.LoadAsync(id);
        if (dto == null) return NotFound();
        ViewBag.RoomCodeAliases = await _roomService.GetRoomCodeAliasesAsync(id);
        dto.Options!.EditExtras = ViewData["CanEditRoomExtras"] is true;
        if (dto.RoomTypeId == null)
        {
            ViewData["RoomTypeFromRoomForm"] = "createTypeFromRoom";
            ViewData["RoomTypeFromRoomChannex"] = await ChannexActiveAsync();
        }

        return View("~/Views/Admin/RoomManagement/Edit.cshtml", dto);
    }

    // "Bu oda için oda tipi oluştur" (22.11.2026, fiyat sadeleştirme 2. aşama): tipi olmayan odanın kayıtlı değerlerinden tip
    // oluşturur ve odayı bağlar (RoomTypeService.CreateForRoomAsync → SaveAsync). Kanal yöneticisine çağrı yoktur; Channex
    // oda tipi eşlemesi odaya bağlı olduğundan değişmez. Sonuç düzenleme sayfasına döner (PRG).
    [HttpPost("CreateTypeFromRoom/{id:int}")]
    [RequirePermission("rooms.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateTypeFromRoom(int id)
    {
        try
        {
            var result = await _roomTypes.CreateForRoomAsync(id);
            if (!result.Success && result.Error == "Oda bulunamadı.") return NotFound();
            TempData[result.Success ? "SuccessMessage" : "ErrorMessage"] = result.Success
                ? "Oda tipi oluşturuldu ve bu oda tipe bağlandı. Fiyatı artık Fiyatlar sayfasında, tipin satırında düzenlenir."
                : result.Error;
        }
        catch (ChannexStagingException ex) { TempData["ErrorMessage"] = this.ChannelProblem(ex); }
        return RedirectToAction(nameof(Edit), new { id });
    }

    // Otelin kanal kaynağı Channex mi (yerel kayıt; Channex'e bağlanılmaz). Bilinemezse uyarı gösterilsin diye true.
    private async Task<bool> ChannexActiveAsync()
    {
        var tenant = HttpContext.RequestServices.GetService<ITenantContext>();
        var channex = HttpContext.RequestServices.GetService<IVA.HotelManagement.Web.Services.ChannexActivationService>();
        if (tenant is not { IsResolved: true } || channex == null) return false;
        try
        {
            var status = await channex.GetStatusAsync(tenant.Tenant.Id, HttpContext.RequestAborted);
            return status.State == IVA.HotelManagement.Web.Services.ChannexActivationState.Active;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return true; }
    }

    [HttpPost("Edit/{id}")]
    [RequirePermission("rooms.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, RoomListDto dto)
    {
        await LoadRoomTypesAsync();
        if (id != dto.Id) return BadRequest();
        if (!ModelState.IsValid)
        {
            dto.Options = await _forms.ChoicesAsync(id, dto.Options);
            ViewBag.RoomCodeAliases = await _roomService.GetRoomCodeAliasesAsync(id);
            return View("~/Views/Admin/RoomManagement/Edit.cshtml", dto);
        }
        ViewBag.RoomCodeAliases = await _roomService.GetRoomCodeAliasesAsync(id);

        bool success;
        string? error;
        try { var saved = await _forms.SaveAsync(dto, false, ViewData["CanEditRoomExtras"] is true); success = saved.Success; error = saved.Error; }
        catch (ChannexStagingException ex)
        {
            ModelState.AddModelError(string.Empty, this.ChannelProblem(ex));
            dto.Options = await _forms.ChoicesAsync(id, dto.Options);
            return View("~/Views/Admin/RoomManagement/Edit.cshtml", dto);
        }

        if (!success)
        {
            ModelState.AddModelError(string.Empty, error!);
            dto.Options = await _forms.ChoicesAsync(id, dto.Options);
            return View("~/Views/Admin/RoomManagement/Edit.cshtml", dto);
        }

        TempData["SuccessMessage"] = $"{dto.Name} başarıyla güncellendi.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("RenameCode/{id:int}")]
    [RequirePermission("rooms.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RenameCode(int id, string? newCode, string? expectedCode)
    {
        if (string.IsNullOrEmpty(expectedCode)) return BadRequest();
        try
        {
            var result = await _roomService.RenameRoomCodeAsync(id, newCode, expectedCode);
            TempData[result.Success ? "SuccessMessage" : "ErrorMessage"] = result.Success
                ? $"Oda kodu {result.OldCode} → {result.NewCode} olarak değiştirildi. Eski takvim bağlantısı çalışmaya devam eder."
                : result.Error;
        }
        catch (ChannexStagingException ex) { TempData["ErrorMessage"] = this.ChannelProblem(ex); }
        return RedirectToAction(nameof(Edit), new { id });
    }

    [HttpPost("RemoveCodeAlias/{id:int}")]
    [RequirePermission("rooms.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveCodeAlias(int id, string? alias)
    {
        try
        {
            var result = await _roomService.RemoveRoomCodeAliasAsync(id, alias);
            TempData[result.Success ? "SuccessMessage" : "ErrorMessage"] = result.Success
                ? "Eski takvim bağlantısı kaldırıldı. Bu adresi kullanan takvim bağlantıları artık çalışmaz." : result.Error;
        }
        catch (ChannexStagingException ex) { TempData["ErrorMessage"] = this.ChannelProblem(ex); }
        return RedirectToAction(nameof(Edit), new { id });
    }

    // ===== FİYATLANDIRMA (Heritage T3d; 23.11.2026'dan beri Fiyatlar sayfasının parçası) =====
    // Sayfa /Admin/Prices'a taşındı: eski adres oraya yönlenir (Fiyatı dene sorgusu korunur). Çok satırlı güncelleme formu
    // (RoomCalendarBulkService: satışa kapat/aç, en az/en çok gece, giriş/çıkış kapat, satışı durdur; eski sezon fiyatı satırı da
    // hâlâ kabul edilir) Sezonlar bölümünün "Satışa kapatma ve en az gece" alt bölümündedir; POST uçları ve davranış aynı, sonuç
    // Fiyatlar sayfasına döner.
    public const string SeasonsUrl = "/Admin/Prices#sezonlar";
    public const string RestrictionsUrl = "/Admin/Prices#kisitlar";

    [HttpGet("Pricing")]
    [RequirePermission("pricing.view")]
    public IActionResult Pricing() =>
        Redirect(Request.Query.ContainsKey("target") ? "/Admin/Prices" + Request.QueryString.Value + "#dene" : SeasonsUrl);

    [HttpPost("Pricing")]
    [RequirePermission("pricing.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Pricing(List<BulkCalendarRowDto>? rows, bool replaceSeasons,
        [FromServices] IRoomCalendarBulkService bulkService, [FromServices] IPermissionService permissionService)
    {
        rows ??= [];
        IReadOnlyList<string> errors;
        if (await PricingRequestErrorAsync(rows, permissionService) is { } requestError)
        {
            errors = [requestError];
        }
        else
        {
            BulkCalendarResult result;
            try { result = await bulkService.ApplyAsync(rows, replaceSeasons); }
            catch (ChannexStagingException ex) { result = new(false, [this.ChannelProblem(ex)], 0, 0, 0, 0, 0, 0); }
            if (result.Success)
            {
                TempData["SuccessMessage"] = await SuccessMessageAsync(rows, result);
                return Redirect(RestrictionsUrl);
            }
            errors = result.Errors.Select(CardError).ToList();
        }

        // Reddedildi: Fiyatlar sayfası, girilen kartlar ve hatalarla (alt bölüm açık).
        var builder = HttpContext.RequestServices.GetRequiredService<IVA.HotelManagement.Web.Services.PricesPageBuilder>();
        return View(IVA.HotelManagement.Web.Services.PricesPageBuilder.ViewPath,
            await builder.BuildAsync(User, new IVA.HotelManagement.Web.Services.PricesPageState { RestrictionRows = rows, RestrictionErrors = errors }));
    }

    // ===== Onay özeti (14.11.2026) =====
    // Kaydetmeden önce: kayıtla aynı bağlama, yetki ve doğrulama; etkilenen oda/gün sayısı ve eski → yeni değerler. Hiçbir şey yazmaz.
    // Yazma yetkisi (pricing.edit) ister: özet yalnız kaydedebilecek kişiye gösterilir.
    [HttpPost("PricingPreview")]
    [RequirePermission("pricing.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> PricingPreview(List<BulkCalendarRowDto>? rows, bool replaceSeasons,
        [FromServices] IRoomCalendarBulkService bulkService, [FromServices] IPermissionService permissionService)
    {
        rows ??= [];
        var fieldErrors = ReversedRanges(rows)
            .Select(index => new { row = index, field = "EndDate", message = ReversedRangeMessage })
            .ToList();
        if (await PricingRequestErrorAsync(rows, permissionService) is { } requestError)
            return Json(new { success = false, errors = new[] { requestError }, fieldErrors });

        var preview = await bulkService.PreviewAsync(rows, replaceSeasons);
        return Json(new
        {
            success = preview.Success,
            errors = preview.Errors.Select(CardError),
            fieldErrors,
            needsReplaceSeasons = preview.NeedsReplaceSeasons,
            roomCount = preview.RoomCount,
            dayCount = preview.DayCount,
            headline = preview.Headline,
            lines = preview.Lines.Select(l => new
            {
                line = l.Line, action = l.Action.ToString(), title = l.Title, summary = l.Summary, notes = l.Notes,
                roomCount = l.RoomCount, dayCount = l.DayCount, nights = l.Nights, changes = l.Changes,
                oldPriceMin = l.OldPriceMin, oldPriceMax = l.OldPriceMax, newPrice = l.NewPrice,
                skippedReserved = l.SkippedReserved, skippedAlreadyClosed = l.SkippedAlreadyClosed, skippedPast = l.SkippedPast
            })
        });
    }

    /// <summary>Ters tarih: bitiş alanının altında gösterilen metin (sunucu doğrulamasıyla aynı anlam).</summary>
    public const string ReversedRangeMessage = "Bitiş tarihi başlangıçtan önce olamaz.";

    private static IEnumerable<int> ReversedRanges(IReadOnlyList<BulkCalendarRowDto> rows) =>
        rows.Select((row, index) => (row, index))
            .Where(x => x.row.StartDate is { } start && x.row.EndDate is { } end && end.Date < start.Date)
            .Select(x => x.index);

    // Formda satırlar "Değişiklik 1, 2…" kartlarıdır; servis iletisindeki satır numarası aynı sırayı söyler.
    private static string CardError(string error) =>
        System.Text.RegularExpressions.Regex.Replace(error, @"^Satır (\d+)", "Değişiklik $1");

    // Bağlama hatası ve takvim yetkisi: kayıt ve özet aynı kuralı uygular.
    private async Task<string?> PricingRequestErrorAsync(IReadOnlyList<BulkCalendarRowDto> rows, IPermissionService permissionService)
    {
        // DecimalFormBinding accepts dot/comma without thousands grouping. Never replace its result,
        // or turn malformed dates/enums/duplicate amounts into a default-valued partial write.
        if (!ModelState.IsValid)
            return "Formdaki geçersiz alanları düzeltin. Tarih, işlem ve tutarları kontrol edin; binlik ayıracı kullanmayın.";
        // Satışa kapatma/açma bir takvim işlemidir: fiyat yetkisine ek olarak takvim yetkisi ister.
        if (rows.Any(r => !r.IsEmpty && r.Action is BulkCalendarAction.Close or BulkCalendarAction.Open)
            && !User.IsInRole("Admin") && !await permissionService.HasPermissionAsync("Manager", "calendar.view"))
            return "Satışa kapatma ve açma için takvim yetkiniz yok.";
        return null;
    }

    // Kayıt bildirimi: tek değişiklikte ne olduğu oda ve tarihle yazılır ("Bungalov 1 · 23–30 Kasım: gecelik fiyat 3.000 ₺ oldu.");
    // birden çok değişiklikte toplam özet.
    private async Task<string> SuccessMessageAsync(IReadOnlyList<BulkCalendarRowDto> rows, BulkCalendarResult result)
    {
        var filled = rows.Where(r => !r.IsEmpty).ToList();
        if (filled.Count != 1 || filled[0] is not { StartDate: { } start, EndDate: { } end } row) return BulkSummary(result);
        var active = (await _roomService.GetAllActiveRoomsAsync()).ToList();
        var names = active.ToDictionary(r => r.Id, r => r.Name);
        // Tip seçimi: tipin adı (tipin odaları kayıtta tipten açıldı); tipsiz odalar adıyla.
        var types = row.SelectedRoomTypeIds
            .Select(id => active.FirstOrDefault(r => r.RoomTypeId == id)?.RoomTypeName)
            .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!);
        var rooms = types.Concat(row.SelectedRoomIds.Select(id => names.GetValueOrDefault(id) ?? id.ToString(CultureInfo.InvariantCulture))).ToList();
        var title = BulkCalendarText.Title(rooms, start, end, DateTime.Today);
        var skipped = new List<string>();
        if (result.SkippedReserved > 0) skipped.Add($"{result.SkippedReserved} rezervasyonlu");
        if (result.SkippedAlreadyClosed > 0) skipped.Add($"{result.SkippedAlreadyClosed} zaten kapalı");
        if (result.SkippedPast > 0) skipped.Add($"{result.SkippedPast} geçmiş");
        var skippedText = skipped.Count > 0 ? " Atlanan: " + string.Join(", ", skipped) + " gün." : "";
        return row.Action switch
        {
            BulkCalendarAction.SetPrice => $"{title}: gecelik fiyat {BulkCalendarText.Money(row.Price ?? 0)} oldu.",
            BulkCalendarAction.Close => (result.NightsClosed > 0
                ? $"{title}: {result.NightsClosed} gün satışa kapatıldı."
                : $"{title}: kapatılacak gün yoktu.") + skippedText,
            BulkCalendarAction.Open => result.ClosuresRemoved > 0
                ? $"{title}: {result.ClosuresRemoved} gün satışa açıldı."
                : $"{title}: açılacak elle kapatılmış gün yoktu.",
            _ => $"{title}: {BulkSummary(result)}"
        };
    }

    private static string BulkSummary(BulkCalendarResult result)
    {
        var done = new List<string>();
        if (result.PricesCreated > 0) done.Add($"{result.PricesCreated} sezon fiyatı eklendi");
        if (result.SeasonsAdjusted > 0) done.Add($"{result.SeasonsAdjusted} kayıtlı sezonun tarihleri yeni fiyata bırakıldı");
        if (result.NightsClosed > 0) done.Add($"{result.NightsClosed} gece satışa kapatıldı");
        if (result.ClosuresRemoved > 0) done.Add($"{result.ClosuresRemoved} kapatma kaldırıldı");
        if (result.StayRulesSet > 0) done.Add($"{result.StayRulesSet} en az gece kuralı kaydedildi");
        if (result.StayRulesRemoved > 0) done.Add($"{result.StayRulesRemoved} en az gece kuralı kaldırıldı/kısaltıldı");
        if (result.DayClosuresSet > 0) done.Add($"{result.DayClosuresSet} günün giriş/çıkış durumu kaydedildi");
        if (result.DayClosuresRemoved > 0) done.Add($"{result.DayClosuresRemoved} günün giriş/çıkış kapanışı kaldırıldı");
        if (result.MaxStayRulesSet > 0) done.Add($"{result.MaxStayRulesSet} en çok gece kuralı kaydedildi");
        if (result.MaxStayRulesRemoved > 0) done.Add($"{result.MaxStayRulesRemoved} en çok gece kuralı kaldırıldı/kısaltıldı");
        if (result.StopSellSet > 0) done.Add($"{result.StopSellSet} gecenin satışı durduruldu");
        if (result.StopSellRemoved > 0) done.Add($"{result.StopSellRemoved} gecenin satış durdurması kaldırıldı");
        var skipped = new List<string>();
        if (result.SkippedReserved > 0) skipped.Add($"{result.SkippedReserved} rezervasyonlu gece");
        if (result.SkippedAlreadyClosed > 0) skipped.Add($"{result.SkippedAlreadyClosed} zaten kapalı gece");
        if (result.SkippedPast > 0) skipped.Add($"{result.SkippedPast} geçmiş gece");
        var text = done.Count > 0
            ? "Kaydedildi: " + string.Join(", ", done) + "."
            : "Değişiklik yapılmadı; seçilen günler zaten istenen durumda.";
        return skipped.Count > 0 ? $"{text} Atlanan: {string.Join(", ", skipped)}." : text;
    }

    // ===== Kalış kuralı listelerinden silme — oda kimlikleri tenant filtresinden geçer =====

    [HttpPost("DeleteStayRules")]
    [RequirePermission("pricing.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteStayRules(List<int>? ids, [FromServices] IStayRuleService stayRules)
    {
        if (ids is not { Count: > 0 })
            TempData["ErrorMessage"] = "Silmek için en az bir kural seçin.";
        else
            TempData["SuccessMessage"] = $"{await stayRules.DeleteManyAsync(ids)} kalış süresi kuralı silindi.";
        return Redirect("/Admin/Prices#stayRules");
    }

    // Bir satır birden çok günü temsil eder; değer günlerin kayıt kimlikleri, virgülle ayrılmış.
    [HttpPost("DeleteDayClosures")]
    [RequirePermission("pricing.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteDayClosures(List<string>? groups, [FromServices] IStayRuleService stayRules)
    {
        var ids = (groups ?? new List<string>())
            .SelectMany(g => g.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(s => int.TryParse(s, out var id) ? id : 0).Where(id => id > 0).Distinct().ToList();
        if (ids.Count == 0)
            TempData["ErrorMessage"] = "Silmek için en az bir satır seçin.";
        else
            TempData["SuccessMessage"] = $"{await stayRules.DeleteClosuresAsync(ids)} günün giriş/çıkış kapanışı ve satış durdurması kaldırıldı.";
        return Redirect("/Admin/Prices#dayClosures");
    }

    [HttpGet("EditPricing/{id}")]
    [RequirePermission("pricing.edit")]
    public async Task<IActionResult> EditPricing(int id)
    {
        var dto = await _pricingService.GetForEditAsync(id);
        if (dto == null) return NotFound();

        var rooms = await _roomService.GetAllActiveRoomsAsync();
        ViewBag.Rooms = rooms.Select(r => new SelectListItem
        {
            Value = r.Id.ToString(),
            Text = $"{r.Name} (Oda {r.RoomCode})"
        }).ToList();

        return View("~/Views/Admin/RoomManagement/EditPricing.cshtml", dto);
    }

    [HttpPost("EditPricing/{id}")]
    [RequirePermission("pricing.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> EditPricing(int id, RoomPricingDto dto)
    {
        dto.Id = id;

        if (!ModelState.IsValid)
        {
            var rooms = await _roomService.GetAllActiveRoomsAsync();
            ViewBag.Rooms = rooms.Select(r => new SelectListItem
            {
                Value = r.Id.ToString(),
                Text = $"{r.Name} (Oda {r.RoomCode})"
            }).ToList();
            return View("~/Views/Admin/RoomManagement/EditPricing.cshtml", dto);
        }

        var (success, error) = await TryPricingMutationAsync(() => _pricingService.UpdateAsync(dto));

        if (!success)
            TempData["ErrorMessage"] = error;
        else
            TempData["SuccessMessage"] = "Sezon fiyatı güncellendi.";

        return Redirect(SeasonsUrl);
    }

    [HttpPost("DeletePricing/{id}")]
    [RequirePermission("pricing.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeletePricing(int id)
    {
        var (success, error) = await TryPricingMutationAsync(() => _pricingService.DeleteAsync(id));

        if (!success)
            TempData["ErrorMessage"] = error;
        else
            TempData["SuccessMessage"] = "Fiyat kaydı silindi.";

        return Redirect(SeasonsUrl);
    }


    // 2. aşama: listede bir satır bir oda tipinin aynı sezonudur; değeri tipin odalarındaki kayıt kimlikleri, virgülle ayrılmış
    // ("12,13,14"). Tek kimlik de geçerlidir. Kimlikler servisin tenant filtresinden geçer.
    [HttpPost("DeleteSelectedPricings")]
    [RequirePermission("pricing.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteSelectedPricings(List<string>? selectedPricingIds)
    {
        var ids = (selectedPricingIds ?? [])
            .SelectMany(g => g.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(v => int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0)
            .Where(id => id > 0).Distinct().ToList();
        var (success, error) = await TryPricingMutationAsync(() => _pricingService.DeleteBulkAsync(ids));

        if (!success)
            TempData["ErrorMessage"] = error;
        else if (selectedPricingIds is { Count: 1 } && ids.Count > 1)
            TempData["SuccessMessage"] = $"Sezon fiyatı {ids.Count} odadan silindi.";
        else
            TempData["SuccessMessage"] = error ?? "Seçili fiyat kayıtları silindi.";

        return Redirect(SeasonsUrl);
    }

    [HttpGet("Images/{roomId}")]
    [RequirePermission("rooms.edit")]
    public async Task<IActionResult> Images(int roomId)
    {
        var room = await _roomService.GetRoomDetailAsync(roomId);
        if (room == null) return NotFound();

        var images = await _imageService.GetImagesByRoomIdAsync(roomId);

        ViewBag.Room = room;
        return View("~/Views/Admin/RoomManagement/Images.cshtml", images);
    }

    [HttpPost("UploadImages")]
    [RequirePermission("rooms.edit")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(UploadLimits.MaximumRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = UploadLimits.MaximumRequestBytes)]
    public async Task<IActionResult> UploadImages(int roomId, List<IFormFile> photos)
    {
        if (photos == null || !photos.Any())
        {
            TempData["ErrorMessage"] = "Lütfen en az bir fotoğraf seçin.";
            return RedirectToAction(nameof(Images), new { roomId });
        }
        if (UploadLimits.IsBatchTooLarge(photos))
        {
            TempData["ErrorMessage"] = UploadLimits.BatchTooLargeMessage;
            return RedirectToAction(nameof(Images), new { roomId });
        }

        var items = photos.Select(f => new ImageUploadItem
        {
            Stream = f.OpenReadStream(),
            FileName = f.FileName,
            FileSize = f.Length
        }).ToList();

        var (success, error, uploaded) = await _imageService.UploadImagesAsync(roomId, items);

        if (success)
            TempData["SuccessMessage"] = $"{uploaded} dosya yüklendi.";
        if (error != null)
            TempData["ErrorMessage"] = error;

        return RedirectToAction(nameof(Images), new { roomId });
    }

    [HttpPost("DeleteImage/{id}")]
    [RequirePermission("rooms.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteImage(int id, int roomId)
    {
        var (success, error) = await _imageService.DeleteImageAsync(id);

        if (!success)
            TempData["ErrorMessage"] = error;
        else
            TempData["SuccessMessage"] = "Fotoğraf silindi.";

        return RedirectToAction(nameof(Images), new { roomId });
    }

    [HttpPost("SetCover/{id}")]
    [RequirePermission("rooms.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SetCover(int id, int roomId)
    {
        var (success, error) = await _imageService.SetCoverAsync(id);

        if (!success)
            TempData["ErrorMessage"] = error;
        else
            TempData["SuccessMessage"] = "Kapak fotoğrafı güncellendi.";

        return RedirectToAction(nameof(Images), new { roomId });
    }

    [HttpPost("ReorderImages")]
    [RequirePermission("rooms.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ReorderImages([FromBody] ReorderRequest request)
    {
        var (success, error) = await _imageService.ReorderImagesAsync(request.RoomId, request.ImageIds);
        return Json(new { success, error });
    }

    [HttpPost("UpdateAltText")]
    [RequirePermission("rooms.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateAltText([FromBody] AltTextRequest request)
    {
        var (success, error) = await _imageService.UpdateAltTextAsync(request.ImageId, request.AltText);
        return Json(new { success, error });
    }

    public class ReorderRequest
    {
        public int RoomId { get; set; }
        public List<int> ImageIds { get; set; } = new();
    }

    private async Task<(bool Success, string? Error)> TryPricingMutationAsync(
        Func<Task<(bool Success, string? Error)>> action)
    {
        try { return await action(); }
        catch (ChannexStagingException ex) { return (false, this.ChannelProblem(ex)); }
    }

    public class AltTextRequest
    {
        public int ImageId { get; set; }
        public string? AltText { get; set; }
    }

    private async Task LoadRoomTypesAsync()
    {
        ViewBag.RoomTypes = await _roomTypes.GetOptionsAsync();
        var enabled = await _modules.IsEnabledAsync(ModuleKeys.ExtraServices);
        ViewData["RoomExtrasEnabled"] = enabled;
        ViewData["CanEditRoomExtras"] = enabled && (User.IsInRole("Admin") || await _permissions.HasPermissionAsync("Manager", "extraservices.edit"));
    }

}
