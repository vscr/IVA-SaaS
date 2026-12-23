using System.Globalization;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Models;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

// Fiyatlar (23.11.2026): fiyatın tek sayfası. Eski Sezon ve takvim (/Admin/RoomManagement/Pricing) ve Fiyat seçenekleri
// (/Admin/RatePlan) adresleri buraya yönlenir; onların POST uçları (kısıtlar, sezon silme, seçenek ekle/kaydet/sil) çalışmaya
// devam eder ve sonucu bu sayfaya döndürür. Bu denetleyici yalnız iki yeni kaydı taşır: gecelik fiyat tablosu
// (RoomTypeService.SavePricesAsync) ve sezon formu (RoomCalendarBulkService.ApplyAsync, tip bazında). Staff görmez (rol).
[Authorize(Roles = "Admin,Manager")]
[Route("Admin/Prices")]
public class PricesController : Controller
{
    private readonly PricesPageBuilder _page;

    public PricesController(PricesPageBuilder page) => _page = page;

    // "Fiyatı dene" bu sayfanın GET formudur (target, checkIn, nights, adults, ratePlanId); hiçbir şey yazmaz.
    [HttpGet("")]
    [RequirePermission("rooms.view", "pricing.view")]
    public async Task<IActionResult> Index(string? target, DateTime? checkIn, int? nights, int? adults, int? ratePlanId)
    {
        var check = target == null ? null : new PriceCheckRequest(target, checkIn, nights ?? 1, adults ?? 2, ratePlanId);
        return await PageAsync(new PricesPageState { Check = check });
    }

    // ===== 1. Gecelik fiyat =====
    [HttpPost("Nightly")]
    [RequirePermission("rooms.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Nightly(List<NightlyPriceInput>? rows, [FromServices] IRoomTypeService roomTypes)
    {
        rows ??= [];
        // Sayıya çevrilemeyen alan (bağlama hatası) varsayılan değerle kaydedilmez; hata o alanın yanında gösterilir.
        var errors = new List<NightlyPriceError>();
        foreach (var (key, entry) in ModelState)
        {
            if (entry.Errors.Count == 0) continue;
            var match = Regex.Match(key, @"^rows\[(\d+)\]\.(\w+)$");
            errors.Add(match.Success
                ? new(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), match.Groups[2].Value, "Geçerli bir sayı girin (binlik ayıracı kullanmayın).")
                : new(-1, "", "Formdaki geçersiz alanları düzeltin."));
        }
        if (errors.Count == 0)
        {
            NightlyPriceResult result;
            try { result = await roomTypes.SavePricesAsync(rows); }
            catch (ChannexStagingException ex) { result = NightlyPriceResult.Fail([new(-1, "", this.ChannelProblem(ex))]); }
            if (result.Success)
            {
                TempData["SuccessMessage"] = result.UpdatedRooms > 0
                    ? $"Gecelik fiyatlar kaydedildi; {result.UpdatedRooms} odanın fiyatı güncellendi."
                    : "Gecelik fiyatlar kaydedildi.";
                return Redirect("/Admin/Prices#gecelik");
            }
            errors.AddRange(result.Errors);
        }
        ToastMessages.Add(ViewData, ToastMessages.Error, "Kaydedilmedi: " + (errors.FirstOrDefault(e => e.Row < 0)?.Message ?? "işaretli alanları düzeltin."));
        return await PageAsync(new PricesPageState { PostedNightly = rows, NightlyErrors = errors });
    }

    // ===== 2. Sezonlar =====
    // Sezon bir kez tanımlanır (ad, başlangıç, bitiş); her oda tipi ya da tipsiz oda için fiyat girilir, boş satıra sezon yazılmaz.
    // Kayıt mevcut toplu takvim servisinden geçer (tip satırı tipin o anki bütün aktif odalarına açılır, Channex fiyat kilidi,
    // tenant filtresi). Düzenlemede kartın eski kayıtları aynı transaction'da silinip yenileri yazılır.
    [HttpPost("Season")]
    [RequirePermission("pricing.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Season(SeasonInput input, [FromServices] IRoomCalendarBulkService bulk, [FromServices] IRoomService rooms)
    {
        input.Prices ??= [];
        var key = string.IsNullOrWhiteSpace(input.FormKey) ? SeasonFormState.New : input.FormKey.Trim();
        var targets = PricingTargets.Build(await rooms.GetAllActiveRoomsAsync());
        var errors = new Dictionary<string, string>();
        var formErrors = new List<string>();
        var name = input.Name?.Trim();

        if (string.IsNullOrEmpty(name)) errors["Name"] = "Sezona bir ad verin (ör. Yaz).";
        else if (name.Length > 100) errors["Name"] = "Sezon adı en fazla 100 karakter olabilir.";
        if (ModelState.TryGetValue(nameof(input.StartDate), out var s) && s.Errors.Count > 0 || input.StartDate == null) errors["StartDate"] = "Başlangıç tarihini seçin.";
        if (ModelState.TryGetValue(nameof(input.EndDate), out var e) && e.Errors.Count > 0 || input.EndDate == null) errors["EndDate"] = "Bitiş tarihini seçin.";
        else if (input.StartDate is { } start && input.EndDate is { } end)
        {
            if (end.Date < start.Date) errors["EndDate"] = RoomManagementController.ReversedRangeMessage;
            else if ((end.Date - start.Date).TotalDays >= RoomCalendarBulkService.MaxRangeDays)
                errors["EndDate"] = $"Sezon en fazla {RoomCalendarBulkService.MaxRangeDays} gün olabilir.";
        }

        var rows = new List<BulkCalendarRowDto>();
        var lineTargets = new List<PricingTarget>();
        for (var i = 0; i < input.Prices.Count; i++)
        {
            var line = input.Prices[i];
            var field = "p:" + line.Key;
            if (ModelState.TryGetValue($"Prices[{i}].Price", out var bound) && bound.Errors.Count > 0)
            {
                errors[field] = "Geçerli bir tutar girin (binlik ayıracı kullanmayın).";
                continue;
            }
            if (line.Price == null) continue;
            var target = targets.FirstOrDefault(t => t.Key == line.Key);
            if (target == null) { formErrors.Add("Seçilen oda tipi ya da oda bulunamadı. Sayfayı yenileyin."); continue; }
            if (line.Price <= 0) { errors[field] = "Fiyat sıfırdan büyük olmalı."; continue; }
            if (decimal.Round(line.Price.Value, 2) != line.Price) { errors[field] = "Fiyat en fazla iki ondalık basamak içerebilir."; continue; }
            lineTargets.Add(target);
            rows.Add(new BulkCalendarRowDto
            {
                Action = BulkCalendarAction.SetPrice, StartDate = input.StartDate, EndDate = input.EndDate, Price = line.Price, SeasonName = name,
                RoomTypeIds = target.IsType ? [target.TypeId!.Value] : [], RoomIds = target.IsType ? [] : [target.RoomId!.Value]
            });
        }
        if (rows.Count == 0 && errors.Keys.All(k => !k.StartsWith("p:", StringComparison.Ordinal)) && formErrors.Count == 0)
            formErrors.Add(targets.Count == 0 ? "Sezon eklemek için önce aktif bir oda ekleyin." : "En az bir satıra sezon fiyatı girin.");

        var replacing = key == SeasonFormState.New ? [] : ParseIds(key);
        if (key != SeasonFormState.New && replacing.Count == 0) formErrors.Add("Düzenlenen sezon bulunamadı. Sayfayı yenileyin.");
        var needsReplace = false;
        if (errors.Count == 0 && formErrors.Count == 0)
        {
            BulkCalendarResult result;
            try { result = await bulk.ApplyAsync(rows, input.ReplaceOverlaps, replacing); }
            catch (ChannexStagingException ex) { result = new(false, [this.ChannelProblem(ex)], 0, 0, 0, 0, 0, 0); }
            if (result.Success)
            {
                TempData["SuccessMessage"] = $"\"{name}\" sezonu kaydedildi ({input.StartDate:dd.MM.yyyy} – {input.EndDate:dd.MM.yyyy}).";
                return Redirect("/Admin/Prices#sezonlar");
            }
            foreach (var error in result.Errors)
            {
                if (error == RoomCalendarBulkService.ReplaceSeasonsHint) { needsReplace = true; continue; }
                // Servis iletisi "Satır N: ..." satırın tip/oda adıyla yazılır.
                var m = Regex.Match(error, @"^Satır (\d+): (.*)$");
                formErrors.Add(m.Success && int.TryParse(m.Groups[1].Value, out var n) && n >= 1 && n <= lineTargets.Count
                    ? $"{lineTargets[n - 1].Name}: {m.Groups[2].Value}"
                    : error);
            }
            if (needsReplace)
                formErrors.Add("Bu tarihlerde başka bir sezon var. Çakışan günlerde bu sezon geçerli olsun istiyorsanız aşağıdaki kutuyu işaretleyip yeniden kaydedin.");
        }

        ToastMessages.Add(ViewData, ToastMessages.Error, "Sezon kaydedilmedi; formdaki uyarılara bakın.");
        var state = new SeasonFormState
        {
            FormKey = key, Name = input.Name, StartDate = input.StartDate, EndDate = input.EndDate,
            Prices = input.Prices.Where(p => !string.IsNullOrEmpty(p.Key)).GroupBy(p => p.Key)
                .ToDictionary(g => g.Key, g => RawPrice(g.First(), input.Prices.IndexOf(g.First()))),
            Errors = errors, FormErrors = formErrors, NeedsReplace = needsReplace || input.ReplaceOverlaps, ReplaceOverlaps = input.ReplaceOverlaps
        };
        return await PageAsync(new PricesPageState { Season = state });
    }

    // Girilen değer (bağlanamayan metin dahil) formda kalır.
    private string? RawPrice(SeasonPriceInput line, int index) =>
        ModelState.TryGetValue($"Prices[{index}].Price", out var entry) && entry.AttemptedValue is { } raw
            ? raw
            : line.Price?.ToString("0.##", CultureInfo.InvariantCulture);

    private static List<int> ParseIds(string key) =>
        key.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(v => int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0)
            .Where(id => id > 0).Distinct().ToList();

    private async Task<IActionResult> PageAsync(PricesPageState state) =>
        View(PricesPageBuilder.ViewPath, await _page.BuildAsync(User, state));

    public sealed class SeasonInput
    {
        /// <summary>"new" ya da düzenlenen kartın kayıt kimlikleri (virgüllü).</summary>
        public string? FormKey { get; set; }
        public string? Name { get; set; }
        public DateTime? StartDate { get; set; }
        public DateTime? EndDate { get; set; }
        public List<SeasonPriceInput>? Prices { get; set; }
        public bool ReplaceOverlaps { get; set; }
    }

    public sealed class SeasonPriceInput
    {
        /// <summary>Hedef anahtarı: oda tipi "t12", tipsiz oda "r5" (PricingTarget.Key).</summary>
        public string Key { get; set; } = "";
        public decimal? Price { get; set; }
    }
}
