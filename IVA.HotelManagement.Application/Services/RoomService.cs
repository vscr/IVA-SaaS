using DocumentFormat.OpenXml.Wordprocessing;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

public partial class RoomService : IRoomService
{
    private readonly IRoomRepository _roomRepository;
    private readonly IRoomPricingService _roomPricingService;
    private readonly ApplicationDbContext _context;

    public RoomService(IRoomRepository roomRepository, ApplicationDbContext context, IRoomPricingService roomPricingService )
    {
        _roomRepository = roomRepository;
        _context = context;
        _roomPricingService = roomPricingService;
    }

    public async Task<RoomListDto?> GetByIdAsync(int id)
    {
        var room = await _roomRepository.GetByIdAsync(id);
        if (room == null) return null;

        return new RoomListDto
        {
            Id = room.Id,
            RoomTypeId = room.RoomTypeId,
            MaxChildren = room.MaxChildren,
            RoomCode = room.RoomCode,
            Name = room.Name,
            Description = room.Description,
            Capacity = room.Capacity,
            BasePrice = room.BasePrice,
            ImageUrl = room.ImageUrl,
            IsActive = room.IsActive,
            BaseGuestCount = room.BaseGuestCount,
            ExtraGuestPrice = room.ExtraGuestPrice,
            AreaSqm = room.AreaSqm,
            BedLayout = room.BedLayout,
            ViewDescription = room.ViewDescription,
            PriceIncludesBreakfast = room.PriceIncludesBreakfast,
        };
    }

    public async Task<IEnumerable<RoomListDto>> GetAllActiveRoomsAsync(string? langCode = null)
    {
        var rooms = await _roomRepository.GetAllActiveAsync();

        // Amenities — artık ortak havuzdan (Kind=Amenity, FeatureId != null)
        var roomIds = rooms.Select(r => r.Id).ToList();
        var allAmenityLinks = await _context.RoomFeatures
            .Include(rf => rf.Feature).ThenInclude(f => f!.Translations)
            .Where(rf => roomIds.Contains(rf.RoomId)
                      && rf.FeatureId != null
                      && rf.Feature!.Kind == IVA.HotelManagement.Core.Enums.FeatureKind.Amenity)
            .OrderBy(rf => rf.SortOrder)
            .ToListAsync();

        Dictionary<int, (string Name, string? Description, string? BedLayout, string? ViewDescription)>? translations = null;
        if (!string.IsNullOrEmpty(langCode))
        {
            var lang = await _context.Languages.FirstOrDefaultAsync(l => l.Code == langCode);
            if (lang != null)
            {
                translations = await _context.RoomTranslations
                    .Where(rt => rt.LanguageId == lang.Id)
                    .ToDictionaryAsync(rt => rt.RoomId, rt => (rt.Name, rt.Description, rt.BedLayout, rt.ViewDescription));
            }
        }

        // Bugün geçerli sezon fiyatları — tek sorguda
        var today = DateTime.Today;
        var roomIdList = rooms.Select(r => r.Id).ToList();
        var todayPricings = await _context.RoomPricings
            .Where(p => roomIdList.Contains(p.RoomId)
                     && p.StartDate <= today
                     && p.EndDate >= today)
            .ToListAsync();

        return rooms.Select(r =>
        {
            string? trName = null;
            string? trDesc = null;
            string? trBed = null;
            string? trView = null;
            if (translations != null && translations.TryGetValue(r.Id, out var t))
            {
                trName = t.Name;
                trDesc = t.Description;
                trBed = t.BedLayout;
                trView = t.ViewDescription;
            }

            var todayPricing = todayPricings.FirstOrDefault(p => p.RoomId == r.Id);


            return new RoomListDto
            {
                Id = r.Id,
                RoomTypeId = r.RoomTypeId,
                RoomTypeName = r.RoomType?.Translations.FirstOrDefault(t => t.Language.Code == langCode)?.Name ?? r.RoomType?.Name,
                RoomTypeSortOrder = r.RoomType?.SortOrder ?? int.MaxValue,
                MaxChildren = r.MaxChildren,
                RoomCode = r.RoomCode,
                Name = !string.IsNullOrEmpty(trName) ? trName : r.Name,
                Description = !string.IsNullOrEmpty(trDesc) ? trDesc : r.Description,
                Capacity = r.Capacity,
                BasePrice = r.BasePrice,
                CurrentPrice = todayPricing?.Price ?? r.BasePrice,
                ImageUrl = r.ImageUrl,
                IsActive = r.IsActive,
                AreaSqm = r.AreaSqm,
                BedLayout = trBed ?? r.BedLayout,
                ViewDescription = trView ?? r.ViewDescription,
                PriceIncludesBreakfast = r.PriceIncludesBreakfast,
                Images = r.Images?.OrderBy(i => i.DisplayOrder).Select(i => new RoomImageDto
                {
                    Id = i.Id,
                    RoomId = i.RoomId,
                    FileName = i.FileName,
                    FilePath = i.FilePath,
                    AltText = i.AltText,
                    DisplayOrder = i.DisplayOrder,
                    IsCover = i.IsCover,
                    IsVideo = i.IsVideo,
                    FileSize = i.FileSize
                }).ToList(),
                BaseGuestCount = r.BaseGuestCount,
                ExtraGuestPrice = r.ExtraGuestPrice,
                Amenities = allAmenityLinks
                    .Where(rf => rf.RoomId == r.Id)
                    .Select(rf => new RoomAmenityDto
                    {
                        Id = rf.Id,
                        RoomId = rf.RoomId,
                        IconClass = rf.Feature!.IconClass,
                        SortOrder = rf.SortOrder,
                        Name = rf.Feature.Translations.FirstOrDefault(t => t.LanguageCode == langCode)?.Name
                            ?? rf.Feature.Translations.FirstOrDefault(t => t.LanguageCode == "tr")?.Name
                            ?? ""
                    }).ToList()
            };
        });
    }

    public async Task<RoomDetailDto?> GetRoomDetailAsync(int id, string? langCode = null)
    {
        var room = await _roomRepository.GetByIdWithReservationsAsync(id);
        if (room == null) return null;

        // Çeviri
        string name = room.Name;
        string? description = room.Description;
        string? bedLayout = room.BedLayout;
        string? viewDescription = room.ViewDescription;

        if (!string.IsNullOrEmpty(langCode))
        {
            var lang = await _context.Languages.FirstOrDefaultAsync(l => l.Code == langCode);
            if (lang != null)
            {
                var translation = await _context.RoomTranslations
                    .FirstOrDefaultAsync(rt => rt.RoomId == id && rt.LanguageId == lang.Id);

                if (translation != null)
                {
                    if (!string.IsNullOrEmpty(translation.Name)) name = translation.Name;
                    if (!string.IsNullOrEmpty(translation.Description)) description = translation.Description;
                    if (!string.IsNullOrEmpty(translation.BedLayout)) bedLayout = translation.BedLayout;
                    if (!string.IsNullOrEmpty(translation.ViewDescription)) viewDescription = translation.ViewDescription;
                }
            }
        }

        // Tüm bağlar tek sorguda — Kind ile ayırıyoruz
        var allLinks = await _context.RoomFeatures
            .Include(rf => rf.Feature).ThenInclude(f => f!.Translations)
            .Where(rf => rf.RoomId == id && rf.FeatureId != null)
            .OrderBy(rf => rf.SortOrder)
            .ToListAsync();

        var todayPricing = await _context.RoomPricings
               .FirstOrDefaultAsync(p => p.RoomId == id
                   && p.StartDate <= DateTime.Today
                   && p.EndDate >= DateTime.Today);

        return new RoomDetailDto
        {
            Id = room.Id,
            RoomTypeId = room.RoomTypeId,
            RoomTypeName = room.RoomType?.Translations.FirstOrDefault(t => t.Language.Code == langCode)?.Name ?? room.RoomType?.Name,
            MaxChildren = room.MaxChildren,
            RoomCode = room.RoomCode,
            Name = name,
            Description = description,
            Capacity = room.Capacity,
            BasePrice = room.BasePrice,
            CurrentPrice = todayPricing?.Price ?? room.BasePrice,
            ImageUrl = room.ImageUrl,
            IsActive = room.IsActive,
            BaseGuestCount = room.BaseGuestCount,
            ExtraGuestPrice = room.ExtraGuestPrice,
            AreaSqm = room.AreaSqm,
            BedLayout = bedLayout,
            ViewDescription = viewDescription,
            PriceIncludesBreakfast = room.PriceIncludesBreakfast,
            ReservedDates = room.Reservations.Select(res => new ReservedDateRange
            {
                CheckIn = res.CheckInDate,
                CheckOut = res.CheckOutDate,
                Status = res.Status.ToString()
            }).ToList(),
            Images = room.Images?.OrderBy(i => i.DisplayOrder).Select(i => new RoomImageDto
            {
                Id = i.Id,
                RoomId = i.RoomId,
                FileName = i.FileName,
                FilePath = i.FilePath,
                AltText = i.AltText,
                DisplayOrder = i.DisplayOrder,
                IsCover = i.IsCover,
                FileSize = i.FileSize,
                IsVideo = i.IsVideo
            }).ToList() ?? new(),
            Amenities = allLinks
                .Where(rf => rf.Feature!.Kind == IVA.HotelManagement.Core.Enums.FeatureKind.Amenity)
                .Select(rf => new RoomAmenityDto
                {
                    Id = rf.Id,
                    RoomId = rf.RoomId,
                    IconClass = rf.Feature!.IconClass,
                    SortOrder = rf.SortOrder,
                    Name = rf.Feature.Translations.FirstOrDefault(t => t.LanguageCode == langCode)?.Name
                        ?? rf.Feature.Translations.FirstOrDefault(t => t.LanguageCode == "tr")?.Name
                        ?? ""
                }).ToList(),
            Features = allLinks
                .Where(rf => rf.Feature!.Kind == IVA.HotelManagement.Core.Enums.FeatureKind.Feature)
                .Select(rf => new RoomFeatureDto
                {
                    Id = rf.Id,
                    RoomId = rf.RoomId,
                    IconClass = rf.Feature!.IconClass,
                    Quantity = rf.Quantity,
                    SortOrder = rf.SortOrder,
                    Name = rf.Feature.Translations.FirstOrDefault(t => t.LanguageCode == langCode)?.Name
                        ?? rf.Feature.Translations.FirstOrDefault(t => t.LanguageCode == "tr")?.Name
                        ?? ""
                }).ToList()

        };
    }

    public async Task<IEnumerable<RoomListDto>> GetAllRoomsAsync()
    {
        var rooms = await _roomRepository.GetAllAsync();
        return rooms.Select(r => new RoomListDto
        {
            Id = r.Id,
            RoomTypeId = r.RoomTypeId,
            RoomTypeName = r.RoomType?.Name,
            RoomTypeSortOrder = r.RoomType?.SortOrder ?? int.MaxValue,
            MaxChildren = r.MaxChildren,
            RoomCode = r.RoomCode,
            Name = r.Name,
            Description = r.Description,
            Capacity = r.Capacity,
            BasePrice = r.BasePrice,
            ImageUrl = r.ImageUrl,
            IsActive = r.IsActive,
            BaseGuestCount = r.BaseGuestCount,
            ExtraGuestPrice = r.ExtraGuestPrice,
            AreaSqm = r.AreaSqm,
            BedLayout = r.BedLayout,
            ViewDescription = r.ViewDescription,
            PriceIncludesBreakfast = r.PriceIncludesBreakfast,
        });
    }

    public async Task<(bool Success, string? Error)> UpdateRoomAsync(RoomListDto dto)
    {
        var detailError = ValidateHeritageDetails(dto);
        if (detailError != null) return (false, detailError);
        await using var gate = await _roomRepository.AcquireChannexMutationLockAsync();
        var typeId = await ResolveRoomTypeIdAsync(dto.RoomTypeId);
        if (dto.RoomTypeId is > 0 && typeId == null) return (false, "Oda tipi bulunamadı.");
        var room = await _roomRepository.GetByIdAsync(dto.Id);
        if (room == null)
            return (false, "Oda bulunamadı.");

        room.Name = dto.Name;
        room.Description = dto.Description;
        room.Capacity = dto.Capacity;
        room.BasePrice = dto.BasePrice;
        room.IsActive = dto.IsActive;
        room.BaseGuestCount = dto.BaseGuestCount;
        room.MaxChildren = dto.MaxChildren;
        room.RoomTypeId = typeId;
        room.ExtraGuestPrice = dto.ExtraGuestPrice;
        room.AreaSqm = dto.AreaSqm;
        room.BedLayout = dto.BedLayout?.Trim();
        room.ViewDescription = dto.ViewDescription?.Trim();
        room.PriceIncludesBreakfast = dto.PriceIncludesBreakfast;

        await _roomRepository.UpdateAsync(room);
        return (true, null);
    }

    public async Task<(bool Success, string? Error, int? RoomId)> CreateRoomAsync(RoomListDto dto)
    {
        var code = dto.RoomCode?.Trim();
        var codeError = RoomCodeRules.Validate(code);
        if (codeError != null) return (false, codeError, null);
        var detailError = ValidateHeritageDetails(dto);
        if (detailError != null) return (false, detailError, null);
        await using var gate = await _roomRepository.AcquireChannexMutationLockAsync();
        var typeId = await ResolveRoomTypeIdAsync(dto.RoomTypeId);
        if (dto.RoomTypeId is > 0 && typeId == null) return (false, "Oda tipi bulunamadı.", null);
        // Oda kodu benzersiz mi?
        var conflict = await CodeConflictAsync(code!, null);
        if (conflict != null) return (false, conflict, null);

        if (string.IsNullOrWhiteSpace(dto.Name))
            return (false, "Oda adı zorunludur.", null);

        if (string.IsNullOrWhiteSpace(dto.RoomCode))
            return (false, "Oda kodu zorunludur.", null);

        if (dto.BasePrice <= 0)
            return (false, "Gecelik fiyat 0'dan büyük olmalıdır.", null);

        var room = new Room
        {
            RoomCode = code!,
            Name = dto.Name.Trim(),
            Description = dto.Description?.Trim(),
            Capacity = dto.Capacity > 0 ? dto.Capacity : 2,
            BasePrice = dto.BasePrice,
            IsActive = dto.IsActive,
            BaseGuestCount = dto.BaseGuestCount,
            MaxChildren = dto.MaxChildren,
            RoomTypeId = typeId,
            ExtraGuestPrice = dto.ExtraGuestPrice,
            AreaSqm = dto.AreaSqm,
            BedLayout = dto.BedLayout?.Trim(),
            ViewDescription = dto.ViewDescription?.Trim(),
            PriceIncludesBreakfast = dto.PriceIncludesBreakfast,
        };

        var created = await _roomRepository.CreateAsync(room);
        return (true, null, created.Id);
    }

    private static string? ValidateHeritageDetails(RoomListDto dto)
    {
        if (dto.MaxChildren is < 0 or > 6)
            return "Çocuk limiti 0 ile 6 arasında olmalıdır.";
        if (dto.AreaSqm is < 1 or > 2000)
            return "Alan 1 ile 2000 m² arasında olmalıdır.";
        if (dto.BedLayout?.Trim().Length > 200 || dto.ViewDescription?.Trim().Length > 200)
            return "Yatak düzeni ve manzara en fazla 200 karakter olabilir.";
        return null;
    }

    private async Task<int?> ResolveRoomTypeIdAsync(int? id) =>
        id is > 0 && await _context.RoomTypes.AnyAsync(t => t.Id == id) ? id : null;
}
