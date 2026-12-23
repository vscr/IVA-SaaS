using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

// The existing room service retains its non-form callers. The editor coordinates the complete form.
public sealed class RoomFormService(ApplicationDbContext db, IRoomService rooms)
{
    public async Task<RoomListDto?> LoadAsync(int id)
    {
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead) : null;
        var model = await rooms.GetByIdAsync(id);
        if (model != null) model.Options = await ChoicesAsync(id);
        if (tx != null) await tx.CommitAsync();
        return model;
    }

    public async Task<RoomFormOptions> ChoicesAsync(int? roomId, RoomFormOptions? posted = null)
    {
        var links = roomId.HasValue ? await db.RoomFeatures.AsNoTracking().Where(f => f.RoomId == roomId && f.FeatureId != null).ToListAsync() : [];
        var extras = roomId.HasValue ? await db.RoomExtraServices.AsNoTracking().Where(e => e.RoomId == roomId).ToListAsync() : [];
        var features = await db.Features.AsNoTracking().Include(f => f.Translations).ToListAsync();
        var catalog = await db.ExtraServices.AsNoTracking().Include(e => e.Translations).ToListAsync();
        var result = new RoomFormOptions { Version = posted != null ? posted.Version ?? "" : roomId.HasValue ? await VersionAsync(roomId.Value) : "", EditExtras = posted?.EditExtras ?? true };
        foreach (var f in features.Where(f => f.IsActive || links.Any(l => l.FeatureId == f.Id)))
        {
            var link = links.FirstOrDefault(l => l.FeatureId == f.Id); var input = posted?.Features.FirstOrDefault(p => p.Id == f.Id);
            result.Features.Add(new() { Id = f.Id, Name = f.Translations.FirstOrDefault(t => t.LanguageCode == "tr")?.Name
                ?? f.Translations.FirstOrDefault()?.Name ?? $"Özellik {f.Id}", Kind = f.Kind, IsActive = f.IsActive,
                Selected = posted == null ? link != null : input?.Selected == true, Quantity = input?.Quantity ?? link?.Quantity ?? 1 });
        }
        foreach (var e in catalog.Where(e => e.IsActive || extras.Any(l => l.ExtraServiceId == e.Id)).OrderBy(e => e.SortOrder).ThenBy(e => e.Id))
        {
            var link = extras.FirstOrDefault(l => l.ExtraServiceId == e.Id); var input = posted?.Extras.FirstOrDefault(p => p.Id == e.Id);
            result.Extras.Add(new() { Id = e.Id, Name = e.Translations.FirstOrDefault(t => t.LanguageCode == "tr")?.Name ?? e.Name,
                PricingType = e.PricingType, IsActive = e.IsActive, Selected = posted?.EditExtras == true ? input?.Selected == true : link != null,
                Price = input?.Price ?? (link?.Price ?? 0).ToString("0.00", CultureInfo.InvariantCulture) });
        }
        result.Features = result.Features.OrderBy(f => f.Kind).ThenBy(f => f.Name, StringComparer.Create(CultureInfo.GetCultureInfo("tr-TR"), true)).ToList();
        return result;
    }

    private async Task<string> VersionAsync(int id)
    {
        var room = await db.Rooms.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id);
        var features = await db.RoomFeatures.AsNoTracking().Where(f => f.RoomId == id && f.FeatureId != null)
            .OrderBy(f => f.Id).Select(f => new { f.Id, f.FeatureId, f.Quantity, f.SortOrder }).ToListAsync();
        var extras = await db.RoomExtraServices.AsNoTracking().Where(e => e.RoomId == id).OrderBy(e => e.Id)
            .Select(e => new { e.Id, e.ExtraServiceId, e.Price }).ToListAsync();
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { room, features, extras })));
    }

    /// <summary>
    /// Fiyatın tek düzenlendiği yer oda tipidir (22.11.2026, fiyat sadeleştirme 1. aşama). Tipli odada gecelik fiyat, standart
    /// kişi, ek kişi ücreti ve kahvaltı dahil bilgisi formdan okunmaz: oda aynı tipte kaldıysa kayıtlı değerleri
    /// korunur; tipe yeni bağlanıyorsa (yeni oda ya da tip değişikliği) tipin değerleri alınır. Tipsiz odada fiyat formdan gelir. Dönüş: fiyatın tipten geldiği tipin standart kişi sayısı (doğrulama iletisi için), tipsizse null.
    /// 23.11.2026 (Fiyatlar sayfası): oda düzenlemede fiyat hiç formdan okunmaz; tipsiz odanın fiyatı da Fiyatlar sayfasında
    /// düzenlenir. Kayıtlı oda aynı tipte kaldıysa ya da tipsiz kaldıysa/tipten çıktıysa kayıtlı değerleri korunur; yalnız yeni
    /// bir tipe bağlanınca tipin değerlerini alır. Yeni tipsiz oda oluşturulurken fiyat formdan gelir.
    /// </summary>
    private async Task<int?> ApplyTypePricesAsync(RoomListDto dto, bool create)
    {
        var stored = create ? null : await db.Rooms.AsNoTracking().SingleOrDefaultAsync(r => r.Id == dto.Id);
        if (stored != null && (dto.RoomTypeId is not > 0 || stored.RoomTypeId == dto.RoomTypeId))
        {
            dto.BasePrice = stored.BasePrice;
            dto.BaseGuestCount = stored.BaseGuestCount;
            dto.ExtraGuestPrice = stored.ExtraGuestPrice;
            dto.PriceIncludesBreakfast = stored.PriceIncludesBreakfast;
            return dto.RoomTypeId is > 0 ? dto.BaseGuestCount : null;
        }
        if (dto.RoomTypeId is not > 0) return null;
        var type = await db.RoomTypes.AsNoTracking().SingleOrDefaultAsync(t => t.Id == dto.RoomTypeId);
        if (type == null) return null; // Bulunamayan tip RoomService'te reddedilir.
        dto.BasePrice = type.BasePrice;
        dto.BaseGuestCount = type.BaseGuestCount;
        dto.ExtraGuestPrice = type.ExtraGuestPrice;
        dto.PriceIncludesBreakfast = type.PriceIncludesBreakfast;
        return dto.BaseGuestCount;
    }

    public async Task<(bool Success, string? Error, int? RoomId)> SaveAsync(RoomListDto dto, bool create, bool canEditExtras = true)
    {
        string? Error(int? typeGuests)
        {
            if (string.IsNullOrWhiteSpace(dto.Name) || dto.Name.Trim().Length > 100) return "Oda adı 1–100 karakter olmalıdır.";
            if (dto.Description?.Length > 4000) return "Oda açıklaması en fazla 4000 karakter olabilir.";
            if (typeGuests is { } guests && dto.Capacity is >= 1 and <= 12 && guests > dto.Capacity)
                return $"Kapasite, oda tipindeki standart kişi sayısından ({guests}) küçük olamaz.";
            if (dto.Capacity is < 1 or > 12 || dto.BaseGuestCount < 1 || dto.BaseGuestCount > dto.Capacity) return "Kapasite 1–12; standart kişi sayısı 1 ile kapasite arasında olmalıdır.";
            if (dto.BasePrice < 0 || dto.ExtraGuestPrice < 0) return "Oda ve kişi ücretleri negatif olamaz.";
            if (new[] { dto.BasePrice, dto.ExtraGuestPrice }.Any(p => p > 9999999999999999.99m || decimal.Round(p, 2) != p)) return "Ücretler en fazla iki ondalık basamak içerebilir.";
            return null;
        }
        var options = dto.Options;
        var selectedFeatures = options?.Features.Where(f => f.Selected).ToList() ?? [];
        var selectedExtras = options?.Extras.Where(e => e.Selected).ToList() ?? [];
        if (selectedFeatures.Select(f => f.Id).Distinct().Count() != selectedFeatures.Count || selectedExtras.Select(e => e.Id).Distinct().Count() != selectedExtras.Count)
            return (false, "Aynı özellik veya ek hizmet iki kez seçilemez.", null);
        if (options?.EditExtras == true && !canEditExtras) return (false, "Ek hizmet atamalarını değiştirme yetkiniz yok.", null);
        await using var gate = await RoomMutationGate.AcquireAsync(db);
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync() : null;
        async Task<(bool, string?, int?)> Reject(string message)
        { if (tx != null) await tx.RollbackAsync(); db.ChangeTracker.Clear(); return (false, message, null); }
        try
        {
            // Fiyat alanları tip kilidinin altında çözülür (RoomTypeService.SaveAsync aynı kilitle odalara yazar).
            if (Error(await ApplyTypePricesAsync(dto, create)) is { } error) return await Reject(error);
            dto.Name = dto.Name.Trim();
            if (!create)
            {
                var room = await db.Rooms.SingleOrDefaultAsync(r => r.Id == dto.Id);
                if (room == null) return await Reject("Oda bulunamadı.");
                await db.Entry(room).ReloadAsync(); // A stale tracked room must not resurrect a renamed code.
                if (options != null && options.Version != await VersionAsync(dto.Id)) return await Reject("Oda veya seçimler başka bir işlemde değişmiş. Sayfayı yenileyin.");
            }
            var oldFeatures = create ? [] : await db.RoomFeatures.Where(f => f.RoomId == dto.Id && f.FeatureId != null).ToListAsync();
            var oldExtras = create ? [] : await db.RoomExtraServices.Where(e => e.RoomId == dto.Id).ToListAsync();
            var featureIds = selectedFeatures.Select(f => f.Id).ToArray();
            var catalog = await db.Features.Where(f => featureIds.Contains(f.Id)).ToDictionaryAsync(f => f.Id);
            foreach (var f in selectedFeatures)
            {
                if (!catalog.TryGetValue(f.Id, out var definition) || !definition.IsActive && !oldFeatures.Any(l => l.FeatureId == f.Id)) return await Reject("Seçilen özellik bulunamadı veya pasif. Sayfayı yenileyin.");
                if (definition.Kind == FeatureKind.Feature && f.Quantity is < 1 or > 999) return await Reject("Özellik adedi 1–999 arasında olmalıdır.");
            }
            var prices = new Dictionary<int, decimal>();
            if (options?.EditExtras == true)
            {
                var extraIds = selectedExtras.Select(e => e.Id).ToArray();
                var extraCatalog = await db.ExtraServices.Where(e => extraIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id);
                foreach (var e in selectedExtras)
                {
                    if (!extraCatalog.TryGetValue(e.Id, out var definition) || !definition.IsActive && !oldExtras.Any(l => l.ExtraServiceId == e.Id)) return await Reject("Seçilen ek hizmet bulunamadı veya pasif. Sayfayı yenileyin.");
                    if (!decimal.TryParse(e.Price?.Trim().Replace(',', '.'), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var price)
                        || price < 0 || price > 9999999999999999.99m || decimal.Round(price, 2) != price) return await Reject("Ek hizmet fiyatı negatif olamaz ve en fazla iki ondalık basamak içerebilir.");
                    prices.Add(e.Id, price);
                }
            }
            int id;
            if (create)
            { var saved = await rooms.CreateRoomAsync(dto); if (!saved.Success) return await Reject(saved.Error!); id = saved.RoomId!.Value; }
            else
            { var saved = await rooms.UpdateRoomAsync(dto); if (!saved.Success) return await Reject(saved.Error!); id = dto.Id; }
            var target = await db.Rooms.SingleAsync(r => r.Id == id);
            if (options != null)
            {
                foreach (var link in oldFeatures.Where(l => !featureIds.Contains(l.FeatureId!.Value))) db.RoomFeatures.Remove(link);
                var order = oldFeatures.Select(l => l.SortOrder).DefaultIfEmpty(0).Max();
                foreach (var f in selectedFeatures)
                {
                    var link = oldFeatures.FirstOrDefault(l => l.FeatureId == f.Id);
                    var quantity = catalog[f.Id].Kind == FeatureKind.Amenity ? 1 : f.Quantity;
                    if (link != null) link.Quantity = quantity;
                    else db.RoomFeatures.Add(new() { RoomId = id, FeatureId = f.Id, Quantity = quantity, SortOrder = ++order });
                }
                if (options.EditExtras)
                {
                    foreach (var link in oldExtras.Where(l => !prices.ContainsKey(l.ExtraServiceId))) db.RoomExtraServices.Remove(link);
                    foreach (var (extra, price) in prices)
                    {
                        var link = oldExtras.FirstOrDefault(l => l.ExtraServiceId == extra);
                        if (link != null) link.Price = price;
                        else db.RoomExtraServices.Add(new() { RoomId = id, ExtraServiceId = extra, Price = price });
                    }
                }
            }
            await db.SaveChangesAsync();
            if (tx != null) await tx.CommitAsync();
            return (true, null, id);
        }
        catch { if (tx != null) await tx.RollbackAsync(CancellationToken.None); db.ChangeTracker.Clear(); throw; }
    }
}
