using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

// Heritage: fiyat planları ("seçenekler"). Standart fiyattan yüzdeyle türetilir, iptal kuralını farklılaştırır.
// ⚠️ Değişiklik MEVCUT REZERVASYONLARI ETKİLEMEZ — plan adı ve koşulu rezervasyon anında dondurulur.
// OTA'ya Standart fiyat her zaman gider; "Rezervasyon sitelerinde sat" işaretli plan Channex'te ayrı rate plan olarak
// satılır (aynı yüzde ve yuvarlamayla). Plan kimlikleri tenant filtresinden geçer.
// 23.11.2026: sayfa Fiyatlar'ın 3. bölümü (/Admin/Prices#secenekler); eski adres oraya yönlenir. POST uçları aynı; sonuç
// Fiyatlar sayfasına döner, reddedilen kayıt aynı formda girilen değerler ve alan hatasıyla çizilir (yönlendirme yok).
// Form yüzdeyi işaretsiz gönderir: PriceDirection (cheaper/pricier/same) + AdjustmentPercent büyüklüğü; kayıtta yine eksi/artı.
[Authorize(Roles = "Admin,Manager")]
[RequirePermission("pricing.view")]
[Route("Admin/[controller]")]
public class RatePlanController : Controller
{
    public const string PageUrl = "/Admin/Prices#secenekler";
    public const string Cheaper = "cheaper", Pricier = "pricier", Same = "same";

    private readonly IRatePlanService _ratePlans;
    private readonly PricesPageBuilder _page;

    public RatePlanController(IRatePlanService ratePlans, PricesPageBuilder page)
    {
        _ratePlans = ratePlans;
        _page = page;
    }

    [HttpGet("")]
    [HttpGet("Index")]
    public IActionResult Index() => Redirect(PageUrl);

    [HttpPost("Create")]
    [ValidateAntiForgeryToken]
    [RequirePermission("pricing.edit")]
    public async Task<IActionResult> Create(RatePlanDto model, string? priceDirection)
    {
        model.Translations ??= new();
        if (FormError(model, priceDirection) is { } invalid) return await RejectedAsync(0, model, invalid, priceDirection);
        var (success, error) = await _ratePlans.CreateAsync(model);
        if (!success) return await RejectedAsync(0, model, new(string.Empty, error ?? "Seçenek eklenemedi."), priceDirection);
        TempData["SuccessMessage"] = RatePlanSummary.SavedMessage(model.Name, null, RatePlanSummary.OnSites(model.SellOnChannels, model.IsActive));
        return Redirect(PageUrl);
    }

    [HttpPost("Update/{id:int}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("pricing.edit")]
    public async Task<IActionResult> Update([FromRoute] int id, RatePlanDto model, string? priceDirection)
    {
        model.Id = id;
        model.Translations ??= new();
        var before = (await _ratePlans.GetAllAsync()).FirstOrDefault(p => p.Id == id);
        if (before == null)
        {
            TempData["ErrorMessage"] = "Seçenek bulunamadı.";
            return Redirect(PageUrl);
        }
        if (FormError(model, priceDirection) is { } invalid) return await RejectedAsync(id, model, invalid, priceDirection);
        var (success, error) = await _ratePlans.UpdateAsync(model);
        if (!success) return await RejectedAsync(id, model, new(string.Empty, error ?? "Seçenek kaydedilemedi."), priceDirection);
        TempData["SuccessMessage"] = RatePlanSummary.SavedMessage(model.Name,
            RatePlanSummary.OnSites(before.SellOnChannels, before.IsActive), RatePlanSummary.OnSites(model.SellOnChannels, model.IsActive));
        return Redirect($"/Admin/Prices#plan-{id}");
    }

    // Satırdaki "Aktif" anahtarı: yalnız etkinliği değiştirir; diğer alanlar ve çeviriler kayıtlı plandan (aynı servis ve doğrulama).
    [HttpPost("SetActive/{id:int}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("pricing.edit")]
    public async Task<IActionResult> SetActive([FromRoute] int id, bool isActive)
    {
        var plan = (await _ratePlans.GetAllAsync()).FirstOrDefault(p => p.Id == id);
        if (plan == null)
        {
            TempData["ErrorMessage"] = "Seçenek bulunamadı.";
            return Redirect(PageUrl);
        }
        var onSitesBefore = RatePlanSummary.OnSites(plan.SellOnChannels, plan.IsActive);
        plan.IsActive = isActive;
        var (success, error) = await _ratePlans.UpdateAsync(plan);
        if (!success) TempData["ErrorMessage"] = error ?? "Seçenek kaydedilemedi.";
        else
        {
            var text = $"\"{plan.Name}\" {(isActive ? "misafire sunuluyor" : "misafire sunulmuyor")}.";
            var onSitesAfter = RatePlanSummary.OnSites(plan.SellOnChannels, plan.IsActive);
            if (onSitesBefore != onSitesAfter) text += onSitesAfter ? " Rezervasyon sitelerinde satışa açılacak." : " Rezervasyon sitelerinde satışa kapatılacak.";
            TempData["SuccessMessage"] = text;
        }
        return Redirect($"/Admin/Prices#plan-{id}");
    }

    [HttpPost("Delete/{id:int}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("pricing.edit")]
    public async Task<IActionResult> Delete([FromRoute] int id)
    {
        var plan = (await _ratePlans.GetAllAsync()).FirstOrDefault(p => p.Id == id);
        if (plan != null && await _ratePlans.DeleteAsync(id))
            TempData["SuccessMessage"] = $"\"{plan.Name}\" seçeneği silindi. Mevcut rezervasyonların seçeneği ve koşulu değişmedi."
                + (RatePlanSummary.OnSites(plan.SellOnChannels, plan.IsActive) ? " Rezervasyon sitelerinde satışa kapatılacak." : "");
        else
            TempData["ErrorMessage"] = "Seçenek bulunamadı.";
        return Redirect(PageUrl);
    }

    /// <summary>
    /// Yön + büyüklük → kayıttaki işaretli yüzde. Yön gönderilmediyse (eski form, API) yüzde olduğu gibi kullanılır.
    /// Dönüş: alana bağlı hata ya da null (model.AdjustmentPercent işaretli hale getirilir).
    /// </summary>
    public static RatePlanValidation.Error? ApplyDirection(RatePlanDto model, string? direction)
    {
        if (string.IsNullOrWhiteSpace(direction)) return null;
        var amount = Math.Abs(model.AdjustmentPercent);
        switch (direction.Trim().ToLowerInvariant())
        {
            case Same:
                model.AdjustmentPercent = 0;
                return null;
            // İşaret hatada da yazılır: reddedilen form aynı yönle yeniden çizilir.
            case Cheaper:
                model.AdjustmentPercent = -amount;
                if (amount == 0) return new(RatePlanValidation.Percent, "Ne kadar ucuz olacağını yüzde olarak girin (ör. 10).");
                if (amount > -RatePlanPricing.MinPercent) return new(RatePlanValidation.Percent, $"İndirim en fazla %{-RatePlanPricing.MinPercent:0} olabilir.");
                return null;
            case Pricier:
                model.AdjustmentPercent = amount;
                if (amount == 0) return new(RatePlanValidation.Percent, "Ne kadar pahalı olacağını yüzde olarak girin (ör. 15).");
                if (amount > RatePlanPricing.MaxPercent) return new(RatePlanValidation.Percent, $"Fark en fazla %{RatePlanPricing.MaxPercent:0} olabilir.");
                return null;
            default:
                return new(RatePlanValidation.Percent, "Fiyatın Standart'a göre nasıl olacağını seçin.");
        }
    }

    // Sayı alanına sayı dışı bir şey yazıldıysa (bağlama hatası) kayıt yapılmaz; yoksa planın kuralları. Boş yüzde kutusu 0
    // sayılır: "Aynı" seçiliyken kutu gizlidir, "Daha ucuz/pahalı" seçiliyken yön kuralı "ne kadar" diye sorar.
    private RatePlanValidation.Error? FormError(RatePlanDto model, string? direction)
    {
        if (ModelState.TryGetValue(nameof(RatePlanDto.AdjustmentPercent), out var pct) && pct.Errors.Count > 0)
        {
            if (!string.IsNullOrWhiteSpace(pct.AttemptedValue)) return new(RatePlanValidation.Percent, "Yüzde bir sayı olmalı (ör. 10).");
            model.AdjustmentPercent = 0;
        }
        if (ModelState.TryGetValue(nameof(RatePlanDto.BoardType), out var board) && board.Errors.Count > 0)
            return new(RatePlanValidation.Board, "Geçersiz pansiyon tipi.");
        if (ModelState.TryGetValue(nameof(RatePlanDto.SortOrder), out var sort) && sort.Errors.Count > 0)
            return new(nameof(RatePlanDto.SortOrder), "Sıra bir tam sayı olmalı.");
        return ApplyDirection(model, direction) ?? RatePlanValidation.Check(model);
    }

    private async Task<IActionResult> RejectedAsync(int formId, RatePlanDto posted, RatePlanValidation.Error error, string? direction)
    {
        ToastMessages.Add(ViewData, ToastMessages.Error, (formId == 0 ? "Seçenek eklenmedi: " : "Seçenek kaydedilmedi: ") + error.Message);
        return View(PricesPageBuilder.ViewPath, await _page.BuildAsync(User,
            new PricesPageState { PlanFormId = formId, PostedPlan = posted, PlanError = error, PlanDirection = direction }));
    }
}
