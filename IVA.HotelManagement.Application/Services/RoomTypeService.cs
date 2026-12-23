using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

// Oda tipi varsayılanları odada saklanır. Gecelik fiyat, standart kişi, ek kişi ücreti ve kahvaltı dahil bilgisi
// Fiyatlar sayfasında düzenlenir; kaydedilince tipin bütün odalarına yazılır. Fiyat dışı alanlarda yalnız eski tip değerini taşıyan odalar değişir; "tümüne uygula" hepsine
// yazar. Fiyat/kapasite yazıları kanal eşitlemesiyle yarışmasın diye aynı tenantın Channex mutasyon kilidi kullanılır.
public class RoomTypeService : IRoomTypeService
{
    private readonly ApplicationDbContext _context;
    private readonly IRoomRepository _roomRepository;

    public RoomTypeService(ApplicationDbContext context, IRoomRepository roomRepository)
    {
        _context = context;
        _roomRepository = roomRepository;
    }

    // Tipten odaya uygulanan alanlar. Etiketler panelde "farklı değer" listesinde görünür.
    // Price: fiyat alanı — "tümüne uygula" anahtarından bağımsız, her kayıtta tipin bütün odalarına yazılır.
    private sealed record Field(string Label, Func<RoomType, object?> OfType, Func<Room, object?> OfRoom, Action<Room, RoomType> Apply, bool Price = false);

    private static readonly Field[] Fields =
    [
        new("Kapasite", t => t.Capacity, r => r.Capacity, (r, t) => r.Capacity = t.Capacity),
        new("Standart kişi", t => t.BaseGuestCount, r => r.BaseGuestCount, (r, t) => r.BaseGuestCount = t.BaseGuestCount, Price: true),
        new("Çocuk limiti", t => t.MaxChildren, r => r.MaxChildren, (r, t) => r.MaxChildren = t.MaxChildren),
        new("Gecelik fiyat", t => t.BasePrice, r => r.BasePrice, (r, t) => r.BasePrice = t.BasePrice, Price: true),
        new("Ek kişi ücreti", t => t.ExtraGuestPrice, r => r.ExtraGuestPrice, (r, t) => r.ExtraGuestPrice = t.ExtraGuestPrice, Price: true),
        new("Alan", t => t.AreaSqm, r => r.AreaSqm, (r, t) => r.AreaSqm = t.AreaSqm),
        new("Yatak düzeni", t => Text(t.BedLayout), r => Text(r.BedLayout), (r, t) => r.BedLayout = Text(t.BedLayout)),
        new("Manzara", t => Text(t.ViewDescription), r => Text(r.ViewDescription), (r, t) => r.ViewDescription = Text(t.ViewDescription)),
        new("Kahvaltı", t => t.PriceIncludesBreakfast, r => r.PriceIncludesBreakfast, (r, t) => r.PriceIncludesBreakfast = t.PriceIncludesBreakfast, Price: true),
    ];

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static List<string> DifferingFields(Room room, RoomType type) =>
        Fields.Where(f => !Equals(f.OfRoom(room), f.OfType(type))).Select(f => f.Label).ToList();

    public async Task<List<RoomTypeListItemDto>> GetAllAsync()
    {
        var types = await _context.RoomTypes.AsNoTracking()
            .Include(t => t.Rooms)
            .OrderBy(t => t.SortOrder).ThenBy(t => t.Name)
            .ToListAsync();

        return types.Select(t => new RoomTypeListItemDto
        {
            Id = t.Id,
            Name = t.Name,
            SortOrder = t.SortOrder,
            Capacity = t.Capacity,
            BasePrice = t.BasePrice,
            RoomLabels = t.Rooms.OrderBy(r => r.RoomCode).Select(r => $"{r.Name} ({r.RoomCode})").ToList(),
            DifferingRooms = t.Rooms.Count(r => DifferingFields(r, t).Count > 0),
        }).ToList();
    }

    public async Task<RoomTypeEditDto?> GetForEditAsync(int id)
    {
        RoomType? type = null;
        if (id != 0)
        {
            type = await _context.RoomTypes.AsNoTracking()
                .Include(t => t.Translations).ThenInclude(tr => tr.Language)
                .Include(t => t.Rooms)
                .FirstOrDefaultAsync(t => t.Id == id);
            if (type == null) return null;
        }

        var dto = type == null ? new RoomTypeEditDto() : new RoomTypeEditDto
        {
            Id = type.Id,
            Name = type.Name,
            SortOrder = type.SortOrder,
            Capacity = type.Capacity,
            BaseGuestCount = type.BaseGuestCount,
            MaxChildren = type.MaxChildren,
            BasePrice = type.BasePrice,
            ExtraGuestPrice = type.ExtraGuestPrice,
            AreaSqm = type.AreaSqm,
            BedLayout = type.BedLayout,
            ViewDescription = type.ViewDescription,
            PriceIncludesBreakfast = type.PriceIncludesBreakfast,
            RoomIds = type.Rooms.Select(r => r.Id).ToList(),
        };

        foreach (var lang in await TranslationLanguagesAsync())
        {
            var tr = type?.Translations.FirstOrDefault(x => x.LanguageId == lang.Id);
            dto.Translations.Add(new RoomTypeTranslationInput
            {
                LangCode = lang.Code,
                LangName = lang.IsActive ? lang.Name : lang.Name + " (pasif)",
                Name = tr?.Name,
                BedLayout = tr?.BedLayout,
                ViewDescription = tr?.ViewDescription,
            });
        }
        return dto;
    }

    // Varsayılan dilin metni tipin kendi alanlarındadır; çeviri diğer diller için.
    // 04.10.2026 (1.3): pasif diller de — dil yayına alınmadan önce tip adları hazırlanabilsin.
    private Task<List<Language>> TranslationLanguagesAsync() =>
        _context.Languages.AsNoTracking()
            .Where(l => !l.IsDefault)
            .OrderBy(l => l.DisplayOrder)
            .ToListAsync();

    public async Task<List<RoomTypeRoomChoiceDto>> GetRoomChoicesAsync(int typeId)
    {
        var rooms = await _context.Rooms.AsNoTracking()
            .Include(r => r.RoomType)
            .OrderBy(r => r.RoomCode)
            .ToListAsync();

        return rooms.Select(r => new RoomTypeRoomChoiceDto
        {
            RoomId = r.Id,
            RoomCode = r.RoomCode,
            Name = r.Name,
            IsActive = r.IsActive,
            RoomTypeId = r.RoomTypeId,
            RoomTypeName = r.RoomType?.Name,
            DifferingFields = r.RoomType != null && r.RoomTypeId == typeId ? DifferingFields(r, r.RoomType) : new(),
        }).ToList();
    }

    public async Task<RoomTypeSaveResult> SaveAsync(RoomTypeEditDto dto, bool applyToAll)
    {
        // Kayıtlı tipin formunda fiyat alanı yok (Fiyatlar sayfası): fiyat tipin kayıtlı değeridir, formdan gelen (boş/0) yok sayılır.
        if (dto.KeepStoredPrices && dto.Id != 0)
        {
            var stored = await _context.RoomTypes.AsNoTracking()
                .Where(t => t.Id == dto.Id)
                .Select(t => new { t.BasePrice, t.BaseGuestCount, t.ExtraGuestPrice, t.PriceIncludesBreakfast })
                .FirstOrDefaultAsync();
            if (stored == null) return RoomTypeSaveResult.Fail("Oda tipi bulunamadı.");
            dto.BasePrice = stored.BasePrice;
            dto.BaseGuestCount = stored.BaseGuestCount;
            dto.ExtraGuestPrice = stored.ExtraGuestPrice;
            dto.PriceIncludesBreakfast = stored.PriceIncludesBreakfast;
        }

        var error = Validate(dto);
        if (error != null) return RoomTypeSaveResult.Fail(error);

        await using var gate = await _roomRepository.AcquireChannexMutationLockAsync();

        var name = dto.Name.Trim();
        if (await _context.RoomTypes.AnyAsync(t => t.Id != dto.Id && t.Name == name))
            return RoomTypeSaveResult.Fail($"'{name}' adında bir oda tipi zaten var.");

        // Validate every selected room before tracking or changing the type. Query filters
        // exclude foreign-tenant IDs; a rejected form must leave this DbContext unchanged.
        var selectedIds = dto.RoomIds.Distinct().ToList();
        var rooms = await _context.Rooms
            .Include(r => r.Translations)
            .Where(r => selectedIds.Contains(r.Id) || (dto.Id != 0 && r.RoomTypeId == dto.Id))
            .ToListAsync();
        if (selectedIds.Any(id => rooms.All(r => r.Id != id)))
            return RoomTypeSaveResult.Fail("Seçilen odalardan biri bulunamadı. Sayfayı yenileyin.");

        RoomType type;
        if (dto.Id == 0)
        {
            type = new RoomType { TenantId = _context.CurrentTenantId };
            _context.RoomTypes.Add(type);
        }
        else
        {
            var found = await _context.RoomTypes.Include(t => t.Translations).FirstOrDefaultAsync(t => t.Id == dto.Id);
            if (found == null) return RoomTypeSaveResult.Fail("Oda tipi bulunamadı.");
            type = found;
            type.UpdatedAt = DateTime.UtcNow;
        }

        // Eski değerler: hangi odanın tip değerini "miras" taşıdığını bununla anlarız.
        var old = Snapshot(type);
        var languages = await TranslationLanguagesAsync();
        var oldTranslations = type.Translations.ToDictionary(t => t.LanguageId, t => (Bed: Text(t.BedLayout), View: Text(t.ViewDescription)));

        type.Name = name;
        type.SortOrder = dto.SortOrder;
        type.Capacity = dto.Capacity;
        type.BaseGuestCount = dto.BaseGuestCount;
        type.MaxChildren = dto.MaxChildren;
        type.BasePrice = dto.BasePrice;
        type.ExtraGuestPrice = dto.ExtraGuestPrice;
        type.AreaSqm = dto.AreaSqm > 0 ? dto.AreaSqm : null;
        type.BedLayout = Text(dto.BedLayout);
        type.ViewDescription = Text(dto.ViewDescription);
        type.PriceIncludesBreakfast = dto.PriceIncludesBreakfast;

        var newTranslations = new Dictionary<int, (string? Bed, string? View)>();
        foreach (var lang in languages)
        {
            var input = dto.Translations.FirstOrDefault(t => string.Equals(t.LangCode, lang.Code, StringComparison.OrdinalIgnoreCase));
            var row = type.Translations.FirstOrDefault(t => t.LanguageId == lang.Id);
            var (trName, bed, view) = (Text(input?.Name), Text(input?.BedLayout), Text(input?.ViewDescription));
            newTranslations[lang.Id] = (bed, view);
            if (trName == null && bed == null && view == null)
            {
                if (row != null) type.Translations.Remove(row);
                continue;
            }
            if (row == null)
            {
                row = new RoomTypeTranslation { TenantId = _context.CurrentTenantId, LanguageId = lang.Id };
                type.Translations.Add(row);
            }
            row.Name = trName;
            row.BedLayout = bed;
            row.ViewDescription = view;
            row.UpdatedAt = DateTime.UtcNow;
        }

        // Oda bağları formdakiyle eşitlenir.
        var updated = new List<Room>();
        var kept = new List<string>();
        var tooSmall = new List<string>();
        foreach (var room in rooms)
        {
            if (!selectedIds.Contains(room.Id))
            {
                room.RoomType = null;
                room.RoomTypeId = null;
                continue;
            }

            var wasInType = dto.Id != 0 && room.RoomTypeId == dto.Id;
            var changed = false;
            var differs = false;
            foreach (var field in Fields)
            {
                var typeChanged = !Equals(field.OfType(old), field.OfType(type));
                if (field.Price || applyToAll || (wasInType && typeChanged && Equals(field.OfRoom(room), field.OfType(old))))
                {
                    if (!Equals(field.OfRoom(room), field.OfType(type)))
                    {
                        field.Apply(room, type);
                        changed = true;
                    }
                }
                else if (wasInType && typeChanged)
                {
                    differs = true;
                }
            }
            // Standart kişi her zaman yazılır, kapasite yalnız miras/tümüne uygula ile: oda kuralı (standart kişi ≤ kapasite) korunur.
            if (room.BaseGuestCount > room.Capacity)
                tooSmall.Add($"{room.Name} ({room.RoomCode}) kapasitesi {room.Capacity}");

            foreach (var lang in languages)
            {
                oldTranslations.TryGetValue(lang.Id, out var oldTr);
                var newTr = newTranslations[lang.Id];
                var roomTr = room.Translations.FirstOrDefault(t => t.LanguageId == lang.Id);
                var bedApplies = applyToAll || (wasInType && oldTr.Bed != newTr.Bed && Text(roomTr?.BedLayout) == oldTr.Bed);
                var viewApplies = applyToAll || (wasInType && oldTr.View != newTr.View && Text(roomTr?.ViewDescription) == oldTr.View);
                if (wasInType && !applyToAll && ((oldTr.Bed != newTr.Bed && !bedApplies) || (oldTr.View != newTr.View && !viewApplies)))
                    differs = true;
                var bed = bedApplies ? newTr.Bed : Text(roomTr?.BedLayout);
                var view = viewApplies ? newTr.View : Text(roomTr?.ViewDescription);
                if (bed == Text(roomTr?.BedLayout) && view == Text(roomTr?.ViewDescription)) continue;

                if (roomTr == null)
                {
                    // Ad boş kalır: misafir sitesi boş çeviri adında odanın kendi adını gösterir.
                    roomTr = new RoomTranslation { TenantId = _context.CurrentTenantId, LanguageId = lang.Id, Name = string.Empty };
                    room.Translations.Add(roomTr);
                }
                roomTr.BedLayout = bed;
                roomTr.ViewDescription = view;
                roomTr.UpdatedAt = DateTime.UtcNow;
                changed = true;
            }

            room.RoomType = type;
            if (changed)
            {
                room.UpdatedAt = DateTime.UtcNow;
                updated.Add(room);
            }
            if (differs) kept.Add($"{room.Name} ({room.RoomCode})");
        }

        if (tooSmall.Count > 0)
        {
            _context.ChangeTracker.Clear();
            return RoomTypeSaveResult.Fail($"Standart kişi sayısı ({type.BaseGuestCount}) bazı odaların kapasitesinden büyük: " +
                string.Join(", ", tooSmall) + ". Standart kişi sayısını düşürün ya da kapasiteyi de tüm odalara uygulayın.");
        }

        await _context.SaveChangesAsync();

        return new RoomTypeSaveResult(true, null, type.Id, updated.Count, kept);
    }

    private static RoomType Snapshot(RoomType t) => new()
    {
        Capacity = t.Capacity,
        BaseGuestCount = t.BaseGuestCount,
        MaxChildren = t.MaxChildren,
        BasePrice = t.BasePrice,
        ExtraGuestPrice = t.ExtraGuestPrice,
        AreaSqm = t.AreaSqm,
        BedLayout = t.BedLayout,
        ViewDescription = t.ViewDescription,
        PriceIncludesBreakfast = t.PriceIncludesBreakfast,
    };

    // Oda formuyla aynı sınırlar (Views/Admin/RoomManagement).
    private static string? Validate(RoomTypeEditDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Name)) return "Tip adı zorunludur.";
        if (dto.Name.Trim().Length > 100) return "Tip adı en fazla 100 karakter olabilir.";
        if (dto.Capacity is < 1 or > 12) return "Kapasite 1 ile 12 arasında olmalıdır.";
        if (dto.BaseGuestCount is < 1 or > 12) return "Standart kişi sayısı 1 ile 12 arasında olmalıdır.";
        if (dto.BaseGuestCount > dto.Capacity) return "Standart kişi sayısı kapasiteden büyük olamaz.";
        if (dto.MaxChildren is < 0 or > 6) return "Çocuk limiti 0 ile 6 arasında olmalıdır.";
        if (dto.BasePrice <= 0) return "Gecelik fiyat 0'dan büyük olmalıdır.";
        if (dto.ExtraGuestPrice < 0) return "Ek kişi ücreti negatif olamaz.";
        // Oda formuyla aynı sınır (RoomFormService).
        if (dto.AreaSqm is < 0 or > 2000) return "Alan 1 ile 2000 m² arasında olmalıdır.";
        var texts = new[] { dto.BedLayout, dto.ViewDescription }
            .Concat(dto.Translations.SelectMany(t => new[] { t.BedLayout, t.ViewDescription }));
        if (texts.Any(t => t?.Trim().Length > 200)) return "Yatak düzeni ve manzara en fazla 200 karakter olabilir.";
        if (dto.Translations.Any(t => t.Name?.Trim().Length > 100)) return "Tip adı çevirisi en fazla 100 karakter olabilir.";
        return null;
    }

    // "Bu oda için oda tipi oluştur" (22.11.2026, fiyat sadeleştirme 2. aşama). Değerler odanın kayıtlı değerleridir; kayıt
    // SaveAsync'ten geçer (doğrulama, Channex mutasyon kilidi, ad tekilliği, oda bağı). "Tümüne uygula" kapalıdır: değerler
    // zaten odanınkiyle aynıdır, oda çevirileri olduğu gibi kalır; odada değişen tek şey tip bağıdır. Kanal yöneticisindeki
    // (Channex) oda tipi eşlemesi odaya bağlıdır (ChannelRoomTypeMember) ve bu işlemden etkilenmez.
    public async Task<RoomTypeSaveResult> CreateForRoomAsync(int roomId)
    {
        var room = await _context.Rooms.AsNoTracking()
            .Include(r => r.Translations)
            .FirstOrDefaultAsync(r => r.Id == roomId);
        if (room == null) return RoomTypeSaveResult.Fail("Oda bulunamadı.");
        if (room.RoomTypeId != null) return RoomTypeSaveResult.Fail("Bu odanın zaten bir oda tipi var.");

        var names = (await _context.RoomTypes.AsNoTracking().Select(t => t.Name).ToListAsync())
            .ToHashSet(StringComparer.Ordinal);
        var name = UniqueName(Text(room.Name) ?? room.RoomCode, room.RoomCode, names);
        var sortOrder = (await _context.RoomTypes.AsNoTracking().MaxAsync(t => (int?)t.SortOrder) ?? 0) + 1;

        var dto = new RoomTypeEditDto
        {
            Name = name,
            SortOrder = sortOrder,
            Capacity = room.Capacity,
            BaseGuestCount = room.BaseGuestCount,
            MaxChildren = room.MaxChildren,
            BasePrice = room.BasePrice,
            ExtraGuestPrice = room.ExtraGuestPrice,
            AreaSqm = room.AreaSqm,
            BedLayout = room.BedLayout,
            ViewDescription = room.ViewDescription,
            PriceIncludesBreakfast = room.PriceIncludesBreakfast,
            RoomIds = [room.Id],
        };
        foreach (var lang in await TranslationLanguagesAsync())
        {
            var tr = room.Translations.FirstOrDefault(t => t.LanguageId == lang.Id);
            var trName = Text(tr?.Name);
            dto.Translations.Add(new RoomTypeTranslationInput
            {
                LangCode = lang.Code,
                LangName = lang.Name,
                Name = trName?.Length > 100 ? trName[..100].TrimEnd() : trName,
                BedLayout = tr?.BedLayout,
                ViewDescription = tr?.ViewDescription,
            });
        }
        return await SaveAsync(dto, applyToAll: false);
    }

    // Oda adı tip adı olur; aynı adlı tip varsa oda kodu, o da doluysa sıra numarası eklenir (en fazla 100 karakter).
    private static string UniqueName(string roomName, string roomCode, IReadOnlySet<string> taken)
    {
        static string Fit(string value, string suffix) =>
            (value.Length + suffix.Length > 100 ? value[..(100 - suffix.Length)].TrimEnd() : value) + suffix;
        var candidate = Fit(roomName, "");
        if (!taken.Contains(candidate)) return candidate;
        candidate = Fit(roomName, $" ({roomCode})");
        for (var i = 2; taken.Contains(candidate); i++) candidate = Fit(roomName, $" ({roomCode}) {i}");
        return candidate;
    }

    // ===== Fiyatlar sayfası: gecelik fiyat tablosu (23.11.2026) =====
    // Tip satırı SaveAsync'teki fiyat alanlarını (Fields, Price: true) aynı kuralla tipe ve tipin bütün odalarına (pasif dahil)
    // yazar. Tipsiz oda satırı odanın kendi alanlarıdır. Sınırlar
    // oda formu ve tip formuyla aynıdır. Tek SaveChanges: ya hepsi ya hiçbiri.
    public const decimal MaxMoney = 9999999999999999.99m;

    public async Task<NightlyPriceResult> SavePricesAsync(IReadOnlyList<NightlyPriceInput> rows)
    {
        var errors = new List<NightlyPriceError>();
        if (rows.Count == 0) return NightlyPriceResult.Fail([new(-1, "", "Kaydedilecek satır yok.")]);
        static bool Money(decimal value) => value <= MaxMoney && decimal.Round(value, 2) == value;
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if ((row.TypeId is > 0) == (row.RoomId is > 0)) errors.Add(new(i, "", "Satır bir oda tipine ya da bir odaya ait olmalı. Sayfayı yenileyin."));
            if (row.BasePrice <= 0) errors.Add(new(i, nameof(row.BasePrice), "Gecelik fiyat 0'dan büyük olmalı."));
            else if (!Money(row.BasePrice)) errors.Add(new(i, nameof(row.BasePrice), "Fiyat en fazla iki ondalık basamak içerebilir."));
            if (row.BaseGuestCount is < 1 or > 12) errors.Add(new(i, nameof(row.BaseGuestCount), "Fiyata dahil kişi 1 ile 12 arasında olmalı."));
            if (row.ExtraGuestPrice < 0) errors.Add(new(i, nameof(row.ExtraGuestPrice), "Ek kişi ücreti negatif olamaz."));
            else if (!Money(row.ExtraGuestPrice)) errors.Add(new(i, nameof(row.ExtraGuestPrice), "Ücret en fazla iki ondalık basamak içerebilir."));
        }
        var duplicate = rows.Select((r, i) => (Key: r.TypeId is > 0 ? "t" + r.TypeId : "r" + r.RoomId, Index: i))
            .GroupBy(x => x.Key).Where(g => g.Count() > 1).SelectMany(g => g.Skip(1));
        foreach (var (_, index) in duplicate) errors.Add(new(index, "", "Aynı satır iki kez gönderildi. Sayfayı yenileyin."));
        if (errors.Count > 0) return NightlyPriceResult.Fail(errors);

        await using var gate = await _roomRepository.AcquireChannexMutationLockAsync();

        // Tenant filtresi: başka otelin tipi ya da odası bulunamaz, satır reddedilir.
        var typeIds = rows.Where(r => r.TypeId is > 0).Select(r => r.TypeId!.Value).ToList();
        var roomIds = rows.Where(r => r.RoomId is > 0).Select(r => r.RoomId!.Value).ToList();
        var types = await _context.RoomTypes.Include(t => t.Rooms).Where(t => typeIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id);
        var rooms = await _context.Rooms.Where(r => roomIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.TypeId is { } typeId)
            {
                if (!types.TryGetValue(typeId, out var type)) { errors.Add(new(i, "", "Oda tipi bulunamadı. Sayfayı yenileyin.")); continue; }
                if (row.BaseGuestCount > type.Capacity)
                    errors.Add(new(i, nameof(row.BaseGuestCount), $"Fiyata dahil kişi, tipin kapasitesinden ({type.Capacity}) büyük olamaz."));
                else if (type.Rooms.Where(r => row.BaseGuestCount > r.Capacity).OrderBy(r => r.RoomCode).ToList() is { Count: > 0 } small)
                    errors.Add(new(i, nameof(row.BaseGuestCount), "Fiyata dahil kişi bazı odaların kapasitesinden büyük: " +
                        string.Join(", ", small.Select(r => $"{r.Name} ({r.RoomCode}) kapasitesi {r.Capacity}")) + "."));
            }
            else if (row.RoomId is { } roomId)
            {
                if (!rooms.TryGetValue(roomId, out var room)) { errors.Add(new(i, "", "Oda bulunamadı. Sayfayı yenileyin.")); continue; }
                if (room.RoomTypeId != null) errors.Add(new(i, "", "Bu oda artık bir oda tipine bağlı; fiyatı tipten gelir. Sayfayı yenileyin."));
                else if (row.BaseGuestCount > room.Capacity)
                    errors.Add(new(i, nameof(row.BaseGuestCount), $"Fiyata dahil kişi, odanın kapasitesinden ({room.Capacity}) büyük olamaz."));
            }
        }
        if (errors.Count > 0)
        {
            _context.ChangeTracker.Clear();
            return NightlyPriceResult.Fail(errors);
        }

        var updated = new HashSet<int>();
        var now = DateTime.UtcNow;
        foreach (var row in rows)
        {
            if (row.TypeId is { } typeId)
            {
                var type = types[typeId];
                type.BasePrice = row.BasePrice;
                type.BaseGuestCount = row.BaseGuestCount;
                type.ExtraGuestPrice = row.ExtraGuestPrice;
                type.PriceIncludesBreakfast = row.PriceIncludesBreakfast;
                type.UpdatedAt = now;
                foreach (var room in type.Rooms)
                {
                    var changed = false;
                    foreach (var field in Fields.Where(f => f.Price && !Equals(f.OfRoom(room), f.OfType(type))))
                    {
                        field.Apply(room, type);
                        changed = true;
                    }
                    if (changed) { room.UpdatedAt = now; updated.Add(room.Id); }
                }
            }
            else
            {
                var room = rooms[row.RoomId!.Value];
                if (room.BasePrice == row.BasePrice && room.BaseGuestCount == row.BaseGuestCount && room.ExtraGuestPrice == row.ExtraGuestPrice
                    && room.PriceIncludesBreakfast == row.PriceIncludesBreakfast) continue;
                room.BasePrice = row.BasePrice;
                room.BaseGuestCount = row.BaseGuestCount;
                room.ExtraGuestPrice = row.ExtraGuestPrice;
                room.PriceIncludesBreakfast = row.PriceIncludesBreakfast;
                room.UpdatedAt = now;
                updated.Add(room.Id);
            }
        }
        await _context.SaveChangesAsync();
        return new NightlyPriceResult(true, [], updated.Count);
    }

    public async Task<(bool Success, string? Error)> DeleteAsync(int id)
    {
        await using var gate = await _roomRepository.AcquireChannexMutationLockAsync();
        var type = await _context.RoomTypes.Include(t => t.Rooms).FirstOrDefaultAsync(t => t.Id == id);
        if (type == null) return (false, "Oda tipi bulunamadı.");

        // Odalar silinmez; değerleri odada saklı olduğu için hiçbir şey değişmez, yalnız gruplama kalkar.
        foreach (var room in type.Rooms)
            room.RoomTypeId = null;
        _context.RoomTypes.Remove(type);
        await _context.SaveChangesAsync();
        return (true, null);
    }

    public async Task<List<RoomTypeOptionDto>> GetOptionsAsync()
    {
        var options = await _context.RoomTypes.AsNoTracking()
            .OrderBy(t => t.SortOrder).ThenBy(t => t.Name)
            .Select(t => new RoomTypeOptionDto
            {
                Id = t.Id,
                Name = t.Name,
                Capacity = t.Capacity,
                BaseGuestCount = t.BaseGuestCount,
                MaxChildren = t.MaxChildren,
                BasePrice = t.BasePrice,
                ExtraGuestPrice = t.ExtraGuestPrice,
                AreaSqm = t.AreaSqm,
                BedLayout = t.BedLayout,
                ViewDescription = t.ViewDescription,
                PriceIncludesBreakfast = t.PriceIncludesBreakfast,
            })
            .ToListAsync();
        return options;
    }
}
