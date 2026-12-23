using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

public class ExtraServiceService : IExtraServiceService
{
    private readonly ApplicationDbContext _context;

    public ExtraServiceService(ApplicationDbContext context)
    {
        _context = context;
    }

    // ===== Admin: ExtraService CRUD =====

    public async Task<List<ExtraServiceDto>> GetAllAsync()
    {
        var entities = await _context.ExtraServices
            .Include(x => x.Translations)
            .OrderBy(x => x.SortOrder)
            .ThenBy(x => x.Name)
            .ToListAsync();

        return entities.Select(ToDto).ToList();
    }

    public async Task<ExtraServiceDto?> GetByIdAsync(int id)
    {
        var entity = await _context.ExtraServices
            .Include(x => x.Translations)
            .FirstOrDefaultAsync(x => x.Id == id);

        return entity == null ? null : ToDto(entity);
    }

    public async Task<int> CreateAsync(ExtraServiceDto dto)
    {
        var entity = NewEntity(dto);

        _context.ExtraServices.Add(entity);
        await _context.SaveChangesAsync();

        return entity.Id;
    }

    public async Task<int> CreateAsync(ExtraServiceDto dto, IReadOnlyCollection<int> roomIds, decimal price)
    {
        if (roomIds.Count == 0) return await CreateAsync(dto);

        // Odaya atama (AssignToRoomAsync) ile aynı kurallar ve kilit; hizmet ve oda satırları tek kayıtta yazılır.
        await using var gate = await RoomMutationGate.AcquireAsync(_context);
        if (!ExtraServicePrice.IsValid(price)) throw new ArgumentException(ExtraServicePrice.Error);
        if (!dto.IsActive) throw new ArgumentException("Pasif ek hizmet odalarda sunulamaz.");
        var ids = roomIds.Distinct().ToList();
        if (await _context.Rooms.CountAsync(x => ids.Contains(x.Id)) != ids.Count) throw new KeyNotFoundException();

        var entity = NewEntity(dto);
        foreach (var roomId in ids)
            entity.RoomExtraServices.Add(new RoomExtraService { RoomId = roomId, Price = price });

        _context.ExtraServices.Add(entity);
        await _context.SaveChangesAsync();

        return entity.Id;
    }

    private ExtraService NewEntity(ExtraServiceDto dto)
    {
        var entity = new ExtraService
        {
            Name = GetFallbackName(dto),
            Description = GetFallbackDescription(dto),
            PricingType = dto.PricingType,
            IsActive = dto.IsActive,
            SortOrder = dto.SortOrder,
            IconClass = dto.IconClass
        };

        SyncTranslations(entity, dto.Translations);
        return entity;
    }

    public async Task UpdateAsync(ExtraServiceDto dto)
    {
        var entity = await _context.ExtraServices
            .Include(x => x.Translations)
            .FirstOrDefaultAsync(x => x.Id == dto.Id);

        if (entity == null) return;

        entity.Name = GetFallbackName(dto);
        entity.Description = GetFallbackDescription(dto);
        entity.PricingType = dto.PricingType;
        entity.IsActive = dto.IsActive;
        entity.SortOrder = dto.SortOrder;
        entity.IconClass = dto.IconClass;

        SyncTranslations(entity, dto.Translations);

        await _context.SaveChangesAsync();
    }

    // Fiyat uçtan uca testi H4 (24.11.2026): rezervasyonda kullanılmış hizmet silinince ReservationExtraService FK'si
    // (NoAction) DbUpdateException → HTTP 500 veriyordu. Önce kullanım sayılır; kullanılmışsa silinmez (rezervasyon
    // geçmişi korunur, cascade yok), çağıran pasife almayı önerir. Kullanılmamış hizmet eskisi gibi oda atamaları ve
    // çevirileriyle silinir. Sayımla silme arasında rezervasyon eklenirse FK hatası yine "kullanımda" sonucuna çevrilir.
    public async Task<ExtraServiceDeleteResult> DeleteAsync(int id)
    {
        var entity = await _context.ExtraServices
            .Include(x => x.Translations)
            .FirstOrDefaultAsync(x => x.Id == id);

        if (entity == null) return ExtraServiceDeleteResult.Missing;

        var used = await UsageCountAsync(id);
        if (used > 0) return ExtraServiceDeleteResult.InUse(used);

        _context.ExtraServices.Remove(entity);
        try
        {
            await _context.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            _context.ChangeTracker.Clear();
            return ExtraServiceDeleteResult.InUse(Math.Max(1, await UsageCountAsync(id)));
        }
        return ExtraServiceDeleteResult.Removed;
    }

    public async Task<bool> DeactivateAsync(int id)
    {
        var entity = await _context.ExtraServices.FirstOrDefaultAsync(x => x.Id == id);
        if (entity == null) return false;
        if (entity.IsActive)
        {
            entity.IsActive = false;
            await _context.SaveChangesAsync();
        }
        return true;
    }

    // Hizmeti satırında taşıyan rezervasyon sayısı (iptal edilmişler dahil: satır geçmişte kalır).
    private Task<int> UsageCountAsync(int id) =>
        _context.ReservationExtraServices.Where(x => x.ExtraServiceId == id).Select(x => x.ReservationId).Distinct().CountAsync();

    // ===== Admin: Odaya atama =====

    public async Task<List<RoomExtraServiceDto>> GetByRoomIdAsync(int roomId)
    {
        var entities = await _context.RoomExtraServices
            .Include(x => x.ExtraService)
                .ThenInclude(x => x.Translations)
            .Where(x => x.RoomId == roomId)
            .OrderBy(x => x.ExtraService.SortOrder)
            .ToListAsync();

        return entities.Select(ToRoomDto).ToList();
    }

    public async Task AssignToRoomAsync(int roomId, int extraServiceId, decimal price)
    {
        await using var gate = await RoomMutationGate.AcquireAsync(_context);
        if (!ExtraServicePrice.IsValid(price)) throw new ArgumentException(ExtraServicePrice.Error);
        if (!await _context.Rooms.AnyAsync(x => x.Id == roomId)) throw new KeyNotFoundException();
        if (!await _context.ExtraServices.AnyAsync(x => x.Id == extraServiceId && x.IsActive))
            throw new ArgumentException("Aktif bir ek hizmet seçin.");
        var exists = await _context.RoomExtraServices
            .AnyAsync(x => x.RoomId == roomId && x.ExtraServiceId == extraServiceId);

        if (exists) return;

        _context.RoomExtraServices.Add(new RoomExtraService
        {
            RoomId = roomId,
            ExtraServiceId = extraServiceId,
            Price = price
        });

        await _context.SaveChangesAsync();
    }

    public async Task UpdateRoomAssignmentAsync(int roomExtraServiceId, decimal price)
    {
        await using var gate = await RoomMutationGate.AcquireAsync(_context);
        if (!ExtraServicePrice.IsValid(price)) throw new ArgumentException(ExtraServicePrice.Error);
        var entity = await _context.RoomExtraServices.FindAsync(roomExtraServiceId);
        if (entity == null) return;

        entity.Price = price;

        await _context.SaveChangesAsync();
    }

    public async Task RemoveFromRoomAsync(int roomExtraServiceId)
    {
        await using var gate = await RoomMutationGate.AcquireAsync(_context);
        var entity = await _context.RoomExtraServices.FindAsync(roomExtraServiceId);
        if (entity == null) return;

        _context.RoomExtraServices.Remove(entity);
        await _context.SaveChangesAsync();
    }

    // ===== Public: Rezervasyon formu =====

    public async Task<List<RoomExtraServiceDto>> GetActiveByRoomIdAsync(int roomId)
    {
        var entities = await _context.RoomExtraServices
            .Include(x => x.ExtraService)
                .ThenInclude(x => x.Translations)
            .Where(x => x.RoomId == roomId && x.ExtraService.IsActive)
            .OrderBy(x => x.ExtraService.SortOrder)
            .ToListAsync();

        return entities.Select(ToRoomDto).ToList();
    }

    public Task<bool> AnyActiveRoomAssignmentAsync() =>
        _context.RoomExtraServices.AnyAsync(x => x.ExtraService.IsActive);

    // ===== Helpers =====

    private static ExtraServiceDto ToDto(ExtraService x)
    {
        var fallbackTranslation = GetFallbackTranslation(x.Translations);

        return new ExtraServiceDto
        {
            Id = x.Id,

            Name = !string.IsNullOrWhiteSpace(fallbackTranslation?.Name)
             ? fallbackTranslation.Name
             : x.Name,

            Description = !string.IsNullOrWhiteSpace(fallbackTranslation?.Description)
             ? fallbackTranslation.Description
             : x.Description,

            PricingType = x.PricingType,
            IsActive = x.IsActive,
            SortOrder = x.SortOrder,
            IconClass = x.IconClass,

            Translations = x.Translations
                .OrderBy(t => GetLanguageOrder(t.LanguageCode))
                .Select(t => new ExtraServiceTranslationDto
                {
                    LanguageCode = t.LanguageCode,
                    Name = t.Name,
                    Description = t.Description
                })
                .ToList()
        };
    }

    private static RoomExtraServiceDto ToRoomDto(RoomExtraService x)
    {
        var fallbackTranslation = GetFallbackTranslation(x.ExtraService.Translations);

        return new RoomExtraServiceDto
        {
            Id = x.Id,
            RoomId = x.RoomId,
            ExtraServiceId = x.ExtraServiceId,

            ExtraServiceName = !string.IsNullOrWhiteSpace(fallbackTranslation?.Name)
              ? fallbackTranslation.Name
              : x.ExtraService.Name,

            Description = !string.IsNullOrWhiteSpace(fallbackTranslation?.Description)
              ? fallbackTranslation.Description
              : x.ExtraService.Description,

            IconClass = x.ExtraService.IconClass,
            PricingType = x.ExtraService.PricingType,
            Price = x.Price,

            Translations = x.ExtraService.Translations
                .OrderBy(t => GetLanguageOrder(t.LanguageCode))
                .Select(t => new ExtraServiceTranslationDto
                {
                    LanguageCode = t.LanguageCode,
                    Name = t.Name,
                    Description = t.Description
                })
                .ToList()
        };
    }

    private void SyncTranslations(
        ExtraService entity,
        IEnumerable<ExtraServiceTranslationDto>? translations)
    {
        var incoming = (translations ?? Enumerable.Empty<ExtraServiceTranslationDto>())
            .Where(t =>
                !string.IsNullOrWhiteSpace(t.LanguageCode) &&
                !string.IsNullOrWhiteSpace(t.Name))
            .Select(t => new
            {
                LanguageCode = t.LanguageCode.Trim().ToLowerInvariant(),
                Name = t.Name!.Trim(),
                Description = string.IsNullOrWhiteSpace(t.Description)
                    ? null
                    : t.Description.Trim()
            })
            .GroupBy(t => t.LanguageCode)
            .Select(g => g.First())
            .ToList();

        var incomingCodes = incoming
            .Select(t => t.LanguageCode)
            .ToHashSet();

        var removeList = entity.Translations
            .Where(t => !incomingCodes.Contains(t.LanguageCode))
            .ToList();

        if (removeList.Any())
        {
            _context.ExtraServiceTranslations.RemoveRange(removeList);
        }

        foreach (var dto in incoming)
        {
            var existing = entity.Translations
                .FirstOrDefault(t => t.LanguageCode == dto.LanguageCode);

            if (existing == null)
            {
                entity.Translations.Add(new ExtraServiceTranslation
                {
                    LanguageCode = dto.LanguageCode,
                    Name = dto.Name,
                    Description = dto.Description
                });
            }
            else
            {
                existing.Name = dto.Name;
                existing.Description = dto.Description;
            }
        }
    }

    private static string GetFallbackName(ExtraServiceDto dto)
    {
        if (!string.IsNullOrWhiteSpace(dto.Name))
            return dto.Name.Trim();

        var translation = dto.Translations
            .FirstOrDefault(t => t.LanguageCode.Equals("tr", StringComparison.OrdinalIgnoreCase))
            ?? dto.Translations.FirstOrDefault();

        return translation?.Name?.Trim() ?? string.Empty;
    }

    private static string? GetFallbackDescription(ExtraServiceDto dto)
    {
        if (!string.IsNullOrWhiteSpace(dto.Description))
            return dto.Description.Trim();

        var translation = dto.Translations
            .FirstOrDefault(t => t.LanguageCode.Equals("tr", StringComparison.OrdinalIgnoreCase))
            ?? dto.Translations.FirstOrDefault();

        return string.IsNullOrWhiteSpace(translation?.Description)
            ? null
            : translation.Description.Trim();
    }

    private static ExtraServiceTranslation? GetFallbackTranslation(
        IEnumerable<ExtraServiceTranslation> translations)
    {
        return translations.FirstOrDefault(t => t.LanguageCode == "tr")
            ?? translations.FirstOrDefault();
    }

    private static int GetLanguageOrder(string? languageCode)
    {
        return languageCode?.ToLowerInvariant() switch
        {
            "tr" => 1,
            "en" => 2,
            "ar" => 3,
            _ => 99
        };
    }
}
