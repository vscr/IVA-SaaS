using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

// Heritage içerik sayfaları (CMS) yönetimi; her otel yalnız kendi sayfalarını ve görsellerini görür
// (tenant filtresi + tenant yükleme dizini).
// ⚠️ İçerik ham HTML olarak basılmaz — misafire SimpleMarkup ile çevrilir. Panelde
// "HTML yapıştır" gibi bir kaçış yolu bilerek yok (depolanmış XSS riski).
[Authorize(Roles = "Admin,Manager")]
[RequirePermission("pages.view")]
[Route("Admin/[controller]")]
public class PageManagementController : Controller
{
    private readonly IPageService _pageService;
    private readonly IFileUploadService _fileUploadService;
    private readonly ILanguageService _languageService;

    public PageManagementController(
        IPageService pageService,
        IFileUploadService fileUploadService,
        ILanguageService languageService)
    {
        _pageService = pageService;
        _fileUploadService = fileUploadService;
        _languageService = languageService;
    }

    [HttpGet("")]
    [HttpGet("Index")]
    public async Task<IActionResult> Index()
    {
        ViewBag.Pages = await _pageService.GetAllAsync();
        // Görünümler /Views/Admin/... altında; controller adı "PageManagement" olduğu için
        // varsayılan arama yolu (/Views/PageManagement/...) tutmuyor — tam yol veriliyor.
        return View("~/Views/Admin/PageManagement/Index.cshtml");
    }

    [HttpGet("Create")]
    [RequirePermission("pages.edit")]
    public async Task<IActionResult> Create()
    {
        // Yeni sayfa da dil sekmeleriyle açılsın diye boş bir taslak hazırlanır
        var dto = new PageEditDto { IsPublished = false, SortOrder = 0 };
        await FillLanguageTabsAsync(dto);
        return View("~/Views/Admin/PageManagement/Edit.cshtml", dto);
    }

    [HttpPost("Create")]
    [ValidateAntiForgeryToken]
    [RequirePermission("pages.edit")]
    public async Task<IActionResult> Create(PageEditDto model)
    {
        if (string.IsNullOrWhiteSpace(model.Title))
            return await BackToFormAsync(model, "Başlık zorunlu.");

        var result = await _pageService.CreateAsync(model);
        if (!result.Success)
            return await BackToFormAsync(model, result.ErrorMessage!);

        TempData["SuccessMessage"] = "Sayfa oluşturuldu.";
        return Redirect($"/Admin/PageManagement/Edit/{result.PageId}");
    }

    [HttpGet("Edit/{id:int}")]
    [RequirePermission("pages.edit")]
    public async Task<IActionResult> Edit(int id)
    {
        var dto = await _pageService.GetForEditAsync(id);
        if (dto == null)
            return NotFound();

        return View("~/Views/Admin/PageManagement/Edit.cshtml", dto);
    }

    [HttpPost("Edit/{id:int}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("pages.edit")]
    public async Task<IActionResult> Edit(int id, PageEditDto model)
    {
        model.Id = id;

        if (string.IsNullOrWhiteSpace(model.Title))
            return await BackToFormAsync(model, "Başlık zorunlu.");

        var result = await _pageService.UpdateAsync(model);
        if (!result.Success)
            return await BackToFormAsync(model, result.ErrorMessage!);

        TempData["SuccessMessage"] = "Sayfa kaydedildi.";
        return Redirect($"/Admin/PageManagement/Edit/{id}");
    }

    [HttpPost("Delete/{id:int}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("pages.edit")]
    public async Task<IActionResult> Delete(int id)
    {
        // Sayfayla birlikte görselleri de diskten silinir — kayıt gitmeden yolları alıyoruz.
        var page = await _pageService.GetForEditAsync(id);
        if (page == null)
            return NotFound();

        var deleted = await _pageService.DeleteAsync(id);
        if (deleted)
        {
            foreach (var image in page.Images)
                _fileUploadService.DeleteImage(image.FilePath);
        }

        TempData["SuccessMessage"] = "Sayfa silindi.";
        return Redirect("/Admin/PageManagement");
    }

    // Heritage yasal sayfaları: eksik olanlar yayında olmayan, metni boş taslak olarak açılır.
    [HttpPost("CreateLegalPages")]
    [ValidateAntiForgeryToken]
    [RequirePermission("pages.edit")]
    public async Task<IActionResult> CreateLegalPages()
    {
        var created = await _pageService.CreateMissingLegalPagesAsync();
        TempData["SuccessMessage"] = created == 0
            ? "Yasal sayfaların hepsi zaten var."
            : $"{created} yasal sayfa taslak olarak oluşturuldu. Metni kontrol edip yayına alın.";
        return Redirect("/Admin/PageManagement");
    }

    // ===== GALERİ GÖRSELLERİ =====

    [HttpPost("UploadImage/{id:int}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("pages.edit")]
    [RequestSizeLimit(UploadLimits.MaximumRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = UploadLimits.MaximumRequestBytes)]
    public async Task<IActionResult> UploadImage(int id, List<IFormFile> files)
    {
        if (UploadLimits.IsBatchTooLarge(files))
        {
            TempData["ErrorMessage"] = UploadLimits.BatchTooLargeMessage;
            return Redirect($"/Admin/PageManagement/Edit/{id}");
        }
        var page = await _pageService.GetForEditAsync(id);
        if (page == null)
            return NotFound();

        var eklenen = 0;
        var atlanan = new List<string>();

        foreach (var file in files ?? [])
        {
            if (file.Length == 0)
                continue;

            if (!_fileUploadService.IsValidImage(file.FileName, file.Length))
            {
                atlanan.Add(file.FileName);
                continue;
            }

            await using var stream = file.OpenReadStream();
            (string FileName, string FilePath, long FileSize) uploaded;
            try { uploaded = await _fileUploadService.UploadImageAsync(stream, file.FileName, "pages"); }
            catch (ArgumentException)
            {
                atlanan.Add(file.FileName);
                continue;
            }
            await _pageService.AddImageAsync(id, uploaded.FilePath, altText: null);
            eklenen++;
        }

        TempData["SuccessMessage"] = $"{eklenen} görsel eklendi.";
        if (atlanan.Count > 0)
            TempData["ErrorMessage"] = $"Atlanan dosyalar (görsel değil, geçersiz tür veya çok büyük): {string.Join(", ", atlanan)}";

        return Redirect($"/Admin/PageManagement/Edit/{id}");
    }

    // ⚠️ Parametre kaynakları açıkça yazılı: form, görsel kartları için birden çok "imageId"
    // alanı taşıyor; rota değeri karışmasın diye [FromRoute]/[FromForm] belirtildi.
    [HttpPost("DeleteImage/{id:int}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("pages.edit")]
    public async Task<IActionResult> DeleteImage([FromRoute] int id, [FromForm] int pageId)
    {
        var path = await _pageService.DeleteImageAsync(pageId, id);
        if (path != null)
            _fileUploadService.DeleteImage(path);

        TempData["SuccessMessage"] = "Görsel silindi.";
        return Redirect($"/Admin/PageManagement/Edit/{pageId}");
    }

    [HttpPost("UpdateImages/{id:int}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("pages.edit")]
    public async Task<IActionResult> UpdateImages(
        [FromRoute] int id,
        [FromForm] List<int> imageId,
        [FromForm] List<string?> altText,
        [FromForm] List<string?> caption,
        [FromForm] List<int> category)
    {
        for (var i = 0; i < imageId.Count; i++)
        {
            await _pageService.UpdateImageTextAsync(
                id,
                imageId[i],
                i < altText.Count ? altText[i] : null,
                i < caption.Count ? caption[i] : null,
                i < category.Count ? GalleryCategories.FromInt(category[i]) : GalleryCategory.None);
        }

        await _pageService.UpdateImageOrderAsync(id, imageId);

        TempData["SuccessMessage"] = "Görsel açıklamaları ve sırası kaydedildi.";
        return Redirect($"/Admin/PageManagement/Edit/{id}");
    }

    // ===== YARDIMCILAR =====

    private async Task<IActionResult> BackToFormAsync(PageEditDto model, string error)
    {
        TempData["ErrorMessage"] = error;

        if (model.Translations.Count == 0)
            await FillLanguageTabsAsync(model);

        // Kayıtlı sayfanın görselleri formda kaybolmasın
        if (model.Id > 0 && model.Images.Count == 0)
        {
            var current = await _pageService.GetForEditAsync(model.Id);
            if (current != null)
                model.Images = current.Images;
        }

        return View("~/Views/Admin/PageManagement/Edit.cshtml", model);
    }

    // Yeni sayfa da kayıtlı sayfayla aynı dil sekmelerini görsün diye boş sekmeler kurulur.
    private async Task FillLanguageTabsAsync(PageEditDto dto)
    {
        var languages = await _languageService.GetActiveLanguagesAsync();

        dto.Translations = languages
            .Select(l => new PageTranslationDto { LanguageCode = l.Code, LanguageName = l.Name })
            .ToList();
    }

    // Slug önizlemesi — panelde başlık yazılırken adresin nasıl görüneceğini gösterir.
    [HttpGet("SlugPreview")]
    [RequirePermission("pages.edit")]
    public IActionResult SlugPreview(string? text)
    {
        var slug = PageSlug.Normalize(text);
        return Json(new
        {
            slug,
            reserved = PageSlug.IsReserved(slug),
            valid = PageSlug.IsValid(slug)
        });
    }
}
