using System.Globalization;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

/// <summary>
/// Heritage RoomCalendarBulkService (T3d): Fiyatlandırma sayfasının çok satırlı formu. Birden çok oda ve tarih aralığı için sezon
/// fiyatı ekleme, satışa kapatma/açma, en az/en çok gece, giriş/çıkış kapalı gün ve satış durdurma işlemlerini TEK kayıtta uygular. Önce tüm satırlar
/// doğrulanır; biri bile geçersizse hiçbir değişiklik yapılmaz. Geçerliyse satırlar sırayla tek transaction'da uygulanır.
/// Satır oda tipi de alabilir (2. aşama, 22.11.2026): tip doğrulama anında bütün aktif odalarına açılır; başka otelin tipi reddedilir.
/// Bir satır birden çok oda alır (oda başına ayrı sezon kaydı); "üzerine yaz" açıkken yeni sezon aynı odadaki kayıtlı sezonların
/// çakışan gecelerini devralır. Sezon bitiş günü dahildir (fiyat hesabı ve Channex ile aynı).
/// SaaS farkları: Channex'e anlık gönderim yok — kanal planlayıcısı her turda tabloları okur; sezon satırı varsa diğer fiyat
/// yazımları gibi Channex fiyat kilidi alınır. Kapatma kuralı Heritage <c>BlockedDateService.BulkBlockAsync</c> ile aynı (hedefte
/// takvimin tek gün kapatması gibi gün başına "Manual" kayıt); kapatılan odalar oda tahsis kilidi altında rezervasyonla yarışmaz.
/// </summary>
public class RoomCalendarBulkService : IRoomCalendarBulkService
{
    public const int MaxRows = 50;
    public const int MaxRangeDays = 366;

    private readonly ApplicationDbContext _context;
    private readonly TenantAvailabilityCache _availability;

    public RoomCalendarBulkService(ApplicationDbContext context, TenantAvailabilityCache availability)
    {
        _context = context;
        _availability = availability;
    }

    /// <summary>Kayıtlı sezonla çakışma (üzerine yazma kapalıyken) iletisinin son satırı; Fiyatlar sayfası bunu kendi kutusuyla anlatır.</summary>
    public const string ReplaceSeasonsHint =
        "Kayıtlı sezonun bu tarihlerini yeni fiyatla değiştirmek için Gelişmiş bölümündeki \"Mevcut değerlerin üzerine yaz\" seçeneğini işaretleyin.";

    public async Task<BulkCalendarResult> ApplyAsync(IReadOnlyList<BulkCalendarRowDto> rows, bool replaceSeasons = false,
        IReadOnlyCollection<int>? replacingPricingIds = null)
    {
        var replacing = replacingPricingIds?.Where(id => id > 0).Distinct().ToList() ?? [];
        var check = await ValidateAsync(rows, replaceSeasons, replacing);
        if (check.Errors.Count > 0) return new(false, check.Errors, 0, 0, 0, 0, 0, 0);
        var valid = check.Valid;
        var today = DateTime.Today;

        int created = 0, closed = 0, removed = 0, skippedReserved = 0, skippedClosed = 0, skippedPast = 0, adjusted = 0;
        int rulesSet = 0, rulesRemoved = 0, daysSet = 0, daysRemoved = 0, maxSet = 0, maxRemoved = 0, stopSet = 0, stopRemoved = 0;
        // Sezon fiyatı yazımı diğer fiyat yolları (RoomPricingService) gibi Channex kilidini tutar; kilit transaction bitince bırakılır.
        await using var gate = (replacing.Count > 0 || valid.Any(v => v.Row.Action == BulkCalendarAction.SetPrice)) && _context.Database.IsNpgsql()
            ? await AcquireChannexGateAsync()
            : null;
        var replaced = new List<(int RoomId, DateTime Start, DateTime End)>();
        await using (var transaction = await _context.Database.BeginTransactionAsync())
        {
            // Düzenlenen sezonun eski kayıtları (tenant filtreli; doğrulamada hepsinin bulunduğu denetlendi) yenileri yazılmadan silinir.
            if (replacing.Count > 0)
            {
                var old = await _context.RoomPricings.Where(p => replacing.Contains(p.Id)).ToListAsync();
                replaced.AddRange(old.Select(p => (p.RoomId, p.StartDate.Date, p.EndDate.Date)));
                _context.RoomPricings.RemoveRange(old);
                await _context.SaveChangesAsync();
            }
            // Kapatılacak odaların kilitleri baştan ve artan sırayla alınır (rezervasyon kaydıyla aynı sıra): satır satır almak,
            // ters sırada oda seçen bir grup kaydıyla kilitlenmeye yol açabilirdi.
            await RoomAllocationLock.AcquireAsync(_context,
                valid.Where(v => v.Row.Action == BulkCalendarAction.Close).SelectMany(v => v.Rooms));
            foreach (var (row, _, rooms, start, end) in valid)
            {
                switch (row.Action)
                {
                    case BulkCalendarAction.SetPrice:
                        foreach (var roomId in rooms)
                        {
                            if (replaceSeasons) adjusted += await ReleaseNightsAsync(roomId, start, end);
                            _context.RoomPricings.Add(new RoomPricing
                            {
                                RoomId = roomId, StartDate = start, EndDate = end, Price = row.Price!.Value,
                                SeasonName = string.IsNullOrWhiteSpace(row.SeasonName) ? null : row.SeasonName.Trim()
                            });
                            await _context.SaveChangesAsync();
                            created++;
                        }
                        break;
                    case BulkCalendarAction.Close:
                        var block = await BlockAsync(rooms, start, end);
                        closed += block.Blocked;
                        skippedReserved += block.SkippedReserved;
                        skippedClosed += block.SkippedAlreadyBlocked;
                        skippedPast += block.SkippedPast;
                        break;
                    case BulkCalendarAction.Open:
                        removed += await UnblockAsync(rooms, start, end);
                        break;
                    case BulkCalendarAction.MaxStay:
                        // En çok gece seçilen günlerde eskisinin yerini alır (en az gece korunur); 0/boş yalnız kaldırır.
                        var maxFrom = start < today ? today : start;
                        foreach (var roomId in rooms)
                        {
                            var (set, released) = await StayRuleWrites.SetMaxStayAsync(_context, roomId, maxFrom, end, row.MaxNights);
                            maxSet += set;
                            if (set == 0) maxRemoved += released;
                        }
                        break;
                    case BulkCalendarAction.StopSell:
                        // Gün başına: seçilen gecelerde satış durur ya da durdurma kalkar (giriş/çıkış kapanışı korunur).
                        var stopDays = StayRuleWrites.DaysOf(start < today ? today : start, end, row.Weekdays).ToList();
                        foreach (var roomId in rooms)
                        {
                            var (set, dropped) = await StayRuleWrites.SetStopSellAsync(_context, roomId, stopDays, row.StopSell);
                            stopSet += set;
                            stopRemoved += dropped;
                        }
                        break;
                    case BulkCalendarAction.MinStay:
                        // Yeni kural seçilen günlerde eskisinin yerini alır (en çok gece korunur); 0/1/boş yalnız kaldırır. Geçmiş günlere dokunulmaz.
                        var from = start < today ? today : start;
                        foreach (var roomId in rooms)
                        {
                            var (set, released) = await StayRuleWrites.SetMinStayAsync(_context, roomId, from, end, row.MinNights);
                            rulesSet += set;
                            if (set == 0) rulesRemoved += released;
                        }
                        break;
                    case BulkCalendarAction.ArrivalDeparture:
                        // Gün başına satır: seçilen günlerde yeni durum eskisinin yerini alır; iki kutu da boşsa satır silinir.
                        var days = StayRuleWrites.DaysOf(start < today ? today : start, end, row.Weekdays).ToList();
                        foreach (var roomId in rooms)
                        {
                            var (set, dropped) = await StayRuleWrites.SetDayClosuresAsync(_context, roomId, days,
                                row.ClosedToArrival, row.ClosedToDeparture);
                            daysSet += set;
                            daysRemoved += dropped;
                        }
                        break;
                }
            }
            await transaction.CommitAsync();
        }

        // Müsaitlik/fiyat önbellekleri yalnız kayıttan sonra temizlenir (geri alınan işlem önbelleği boşaltmaz).
        foreach (var (_, _, rooms, start, end) in valid)
            foreach (var roomId in rooms)
                _availability.Invalidate(roomId, start, end.AddDays(1));
        foreach (var (roomId, start, end) in replaced)
            _availability.Invalidate(roomId, start, end.AddDays(1));

        return new(true, [], created, closed, removed, skippedReserved, skippedClosed, skippedPast, adjusted, rulesSet, rulesRemoved,
            daysSet, daysRemoved, maxSet, maxRemoved, stopSet, stopRemoved);
    }

    /// <summary>
    /// Kayıt ve önizlemenin ortak doğrulaması (yazmaz). Hata varsa <see cref="Validation.Errors"/> doludur; kayıtlı sezonla çakışma
    /// (üzerine yazma kapalıyken) ayrıca <see cref="Validation.NeedsReplaceSeasons"/> ile bildirilir.
    /// </summary>
    private async Task<Validation> ValidateAsync(IReadOnlyList<BulkCalendarRowDto> rows, bool replaceSeasons, IReadOnlyList<int> replacing)
    {
        var lines = rows.Select((row, index) => (Row: row, Line: index + 1)).Where(x => !x.Row.IsEmpty).ToList();
        if (lines.Count == 0) return Validation.Failed("En az bir satır doldurun.");
        if (lines.Count > MaxRows) return Validation.Failed($"Bir seferde en fazla {MaxRows} satır kaydedilebilir.");
        // Düzenlenen sezonun kayıtları bu otelde hâlâ var olmalı (başka otelin kaydı tenant filtresiyle bulunamaz).
        if (replacing.Count > 0 && await _context.RoomPricings.AsNoTracking().CountAsync(p => replacing.Contains(p.Id)) != replacing.Count)
            return Validation.Failed("Düzenlenen sezon bulunamadı; başka bir işlemde değişmiş olabilir. Sayfayı yenileyin.");

        // Oda tipi seçimi (2. aşama): tip, doğrulama anındaki bütün aktif odalarına açılır; kayıt ve önizleme aynı açılımı kullanır.
        // Tipler tenant filtresinden geçer: başka otelin tipi bulunamaz, satır reddedilir.
        var typeIds = lines.SelectMany(x => x.Row.SelectedRoomTypeIds).Distinct().ToList();
        var typeRooms = typeIds.Count == 0
            ? new Dictionary<int, List<int>>()
            : (await _context.RoomTypes.AsNoTracking()
                    .Where(t => typeIds.Contains(t.Id))
                    .Select(t => new { t.Id, Rooms = t.Rooms.Where(r => r.IsActive).Select(r => r.Id).ToList() })
                    .ToListAsync())
                .ToDictionary(t => t.Id, t => t.Rooms);

        // Oda kimlikleri tenant filtresinden geçer: başka otelin ya da pasif oda seçilemez.
        var roomIds = lines.SelectMany(x => x.Row.SelectedRoomIds).Concat(typeRooms.Values.SelectMany(r => r)).Distinct().ToList();
        var roomInfo = await _context.Rooms.AsNoTracking()
            .Where(r => roomIds.Contains(r.Id) && r.IsActive)
            .Select(r => new RoomInfo(r.Id, r.RoomCode, r.Name, r.BasePrice))
            .ToDictionaryAsync(r => r.Id);
        var roomCodes = roomInfo.ToDictionary(p => p.Key, p => p.Value.Code);
        var today = DateTime.Today;
        var errors = new List<string>();
        var valid = new List<ValidRow>();

        foreach (var (row, line) in lines)
        {
            var errorsBefore = errors.Count;
            var missingType = row.SelectedRoomTypeIds.Any(id => !typeRooms.ContainsKey(id));
            IReadOnlyList<int> rooms = row.SelectedRoomIds
                .Concat(row.SelectedRoomTypeIds.Where(typeRooms.ContainsKey).SelectMany(id => typeRooms[id]))
                .Distinct().ToList();
            if (missingType) errors.Add($"Satır {line}: seçilen oda tipi bulunamadı.");
            else if (row.SelectedRoomTypeIds.Any(id => typeRooms[id].Count == 0)) errors.Add($"Satır {line}: seçilen oda tipinde aktif oda yok.");
            else if (rooms.Count == 0 || rooms.Any(id => !roomCodes.ContainsKey(id))) errors.Add($"Satır {line}: oda seçin.");
            if (row.StartDate is null || row.EndDate is null)
            {
                errors.Add($"Satır {line}: başlangıç ve bitiş tarihini seçin.");
                continue;
            }
            var start = row.StartDate.Value.Date;
            var end = row.EndDate.Value.Date;
            if (end < start) errors.Add($"Satır {line}: bitiş tarihi başlangıçtan önce olamaz.");
            else if ((end - start).TotalDays >= MaxRangeDays) errors.Add($"Satır {line}: aralık en fazla {MaxRangeDays} gün olabilir.");
            switch (row.Action)
            {
                case BulkCalendarAction.SetPrice:
                    if (row.Price is not { } price || price <= 0) errors.Add($"Satır {line}: gecelik fiyat sıfırdan büyük olmalı.");
                    else if (decimal.Round(price, 2) != price) errors.Add($"Satır {line}: fiyat en fazla iki ondalık basamaklı olmalı.");
                    if (row.SeasonName?.Trim().Length > 100) errors.Add($"Satır {line}: sezon adı en fazla 100 karakter olabilir.");
                    break;
                case BulkCalendarAction.Close:
                case BulkCalendarAction.Open:
                    if (end < today) errors.Add($"Satır {line}: geçmiş tarihlerin satış durumu değiştirilemez.");
                    break;
                case BulkCalendarAction.MinStay:
                    if (end < today) errors.Add($"Satır {line}: geçmiş tarihlere en az gece kuralı konamaz.");
                    if (row.MinNights is < 0 or > StayRules.MaxMinNights)
                        errors.Add($"Satır {line}: en az gece 2 ile {StayRules.MaxMinNights} arasında olmalı (kuralı kaldırmak için boş bırakın).");
                    break;
                case BulkCalendarAction.MaxStay:
                    if (end < today) errors.Add($"Satır {line}: geçmiş tarihlere en çok gece kuralı konamaz.");
                    if (row.MaxNights is < 0 or > StayRules.MaxMaxNights)
                        errors.Add($"Satır {line}: en çok gece 1 ile {StayRules.MaxMaxNights} arasında olmalı (kuralı kaldırmak için boş bırakın).");
                    break;
                case BulkCalendarAction.ArrivalDeparture:
                case BulkCalendarAction.StopSell:
                    if (end < today) errors.Add(row.Action == BulkCalendarAction.StopSell
                        ? $"Satır {line}: geçmiş tarihlerin satış durdurması değiştirilemez."
                        : $"Satır {line}: geçmiş tarihlerin giriş/çıkış durumu değiştirilemez.");
                    else if (end >= start && !StayRuleWrites.DaysOf(start < today ? today : start, end, row.Weekdays).Any())
                        errors.Add($"Satır {line}: seçilen aralıkta seçilen haftanın günlerinden hiçbiri yok.");
                    break;
                default:
                    errors.Add($"Satır {line}: işlem seçin.");
                    break;
            }
            if (errors.Count == errorsBefore) valid.Add(new(row, line, rooms, start, end));
        }

        // Sezon fiyatları bitiş günü dahil çakışamaz: önce satırların kendi arasında (üzerine yazma açık olsa da — hangi fiyatın
        // geçerli olacağı belirsiz kalır), sonra kayıtlı sezonlarla (üzerine yazma kapalıysa).
        var prices = valid.Where(v => v.Row.Action == BulkCalendarAction.SetPrice)
            .SelectMany(v => v.Rooms.Select(roomId => (v.Line, RoomId: roomId, v.Start, v.End))).ToList();
        for (var i = 0; i < prices.Count; i++)
            for (var j = i + 1; j < prices.Count; j++)
                if (prices[i].RoomId == prices[j].RoomId && prices[i].Line != prices[j].Line
                    && prices[i].Start <= prices[j].End && prices[j].Start <= prices[i].End)
                    errors.Add($"Satır {prices[i].Line} ve {prices[j].Line}: oda {roomCodes[prices[i].RoomId]} için sezon tarihleri çakışıyor.");
        var existingOverlap = false;
        if (!replaceSeasons)
        {
            foreach (var p in prices)
            {
                var overlapping = await _context.RoomPricings.AsNoTracking()
                    .Where(x => x.RoomId == p.RoomId && x.StartDate <= p.End && x.EndDate >= p.Start && !replacing.Contains(x.Id))
                    .OrderBy(x => x.StartDate).ToListAsync();
                if (overlapping.Count == 0) continue;
                existingOverlap = true;
                var names = string.Join(", ", overlapping.Select(Describe));
                errors.Add($"Satır {p.Line}: oda {roomCodes[p.RoomId]} için bu tarihlerde kayıtlı sezon var ({names}).");
            }
            if (existingOverlap)
                errors.Add(ReplaceSeasonsHint);
        }

        // En az / en çok gece satırları da aynı odada aynı günü iki kez tanımlayamaz (hangisinin geçerli olacağı belirsiz kalır).
        foreach (var (action, label) in new[] { (BulkCalendarAction.MinStay, "en az gece"), (BulkCalendarAction.MaxStay, "en çok gece") })
        {
            var stayRows = valid.Where(v => v.Row.Action == action)
                .SelectMany(v => v.Rooms.Select(roomId => (v.Line, RoomId: roomId, v.Start, v.End))).ToList();
            for (var i = 0; i < stayRows.Count; i++)
                for (var j = i + 1; j < stayRows.Count; j++)
                    if (stayRows[i].RoomId == stayRows[j].RoomId && stayRows[i].Line != stayRows[j].Line
                        && stayRows[i].Start <= stayRows[j].End && stayRows[j].Start <= stayRows[i].End)
                        errors.Add($"Satır {stayRows[i].Line} ve {stayRows[j].Line}: oda {roomCodes[stayRows[i].RoomId]} için {label} tarihleri çakışıyor.");
        }

        // Giriş/çıkış ve satış durdurma satırları da aynı odanın aynı gününü iki kez tanımlayamaz.
        foreach (var (action, label) in new[] { (BulkCalendarAction.ArrivalDeparture, "giriş/çıkış"), (BulkCalendarAction.StopSell, "satış durdurma") })
        {
            var dayRows = valid.Where(v => v.Row.Action == action)
                .SelectMany(v => v.Rooms.Select(roomId => (v.Line, RoomId: roomId, Days: StayRuleWrites.DaysOf(v.Start, v.End, v.Row.Weekdays).ToHashSet()))).ToList();
            for (var i = 0; i < dayRows.Count; i++)
                for (var j = i + 1; j < dayRows.Count; j++)
                    if (dayRows[i].RoomId == dayRows[j].RoomId && dayRows[i].Line != dayRows[j].Line && dayRows[i].Days.Overlaps(dayRows[j].Days))
                        errors.Add($"Satır {dayRows[i].Line} ve {dayRows[j].Line}: oda {roomCodes[dayRows[i].RoomId]} için {label} günleri çakışıyor.");
        }

        // En az gece en çok geceden büyük kalamaz: kayıtlı kurallar ve bu kayıttaki satırlar birlikte, yazım sırasıyla denetlenir.
        if (errors.Count == 0)
        {
            var nightChanges = valid.Where(v => v.Row.Action is BulkCalendarAction.MinStay or BulkCalendarAction.MaxStay)
                .SelectMany(v => v.Rooms.Select(roomId => new StayRuleWrites.NightsChange(roomId, v.Start < today ? today : v.Start, v.End,
                    v.Row.Action == BulkCalendarAction.MinStay,
                    v.Row.Action == BulkCalendarAction.MinStay ? v.Row.MinNights : v.Row.MaxNights)))
                .ToList();
            if (nightChanges.Count > 0 && await StayRuleWrites.NightsConflictAsync(_context, nightChanges) is { } conflict)
                errors.Add(conflict);
        }

        return new(errors.Distinct().ToList(), valid, roomInfo, existingOverlap);
    }


    /// <summary>
    /// Onay özeti (14.11.2026): kayıtla aynı doğrulama, sonra her satır için bugünkü veriden eski → yeni değerler ve etkilenen oda/gün
    /// sayıları. Hiçbir şey yazmaz (yalnız AsNoTracking okuma); kapatma sayıları kayıttaki kapatma planının aynısıdır.
    /// </summary>
    public async Task<BulkCalendarPreview> PreviewAsync(IReadOnlyList<BulkCalendarRowDto> rows, bool replaceSeasons = false)
    {
        var check = await ValidateAsync(rows, replaceSeasons, []);
        if (check.Errors.Count > 0)
            return new BulkCalendarPreview { Success = false, Errors = check.Errors, NeedsReplaceSeasons = check.NeedsReplaceSeasons };

        var today = DateTime.Today;
        var allRooms = new HashSet<int>();
        var allDays = new HashSet<DateTime>();
        var lines = new List<BulkCalendarPreviewLine>();
        foreach (var (row, line, rooms, start, end) in check.Valid)
        {
            var preview = new BulkCalendarPreviewLine
            {
                Line = line, Action = row.Action, Start = start, End = end, RoomCount = rooms.Count,
                RoomNames = rooms.Select(id => check.Rooms[id].Name).ToList()
            };
            // Kural satırları geçmiş günlere dokunmaz (kayıttaki gibi bugünden başlar).
            var ruleFrom = start < today ? today : start;
            IReadOnlyList<DateTime> days = row.Action switch
            {
                BulkCalendarAction.ArrivalDeparture or BulkCalendarAction.StopSell => StayRuleWrites.DaysOf(ruleFrom, end, row.Weekdays).ToList(),
                BulkCalendarAction.MinStay or BulkCalendarAction.MaxStay => StayRuleWrites.DaysOf(ruleFrom, end, []).ToList(),
                _ => StayRuleWrites.DaysOf(start, end, []).ToList()
            };
            preview.DayCount = days.Count;
            switch (row.Action)
            {
                case BulkCalendarAction.SetPrice:
                    await PreviewPriceAsync(preview, rooms, check.Rooms, start, end, row.Price!.Value, replaceSeasons);
                    break;
                case BulkCalendarAction.Close:
                    var plan = await PlanBlockAsync(rooms, start, end);
                    (preview.Changes, preview.SkippedReserved, preview.SkippedAlreadyClosed, preview.SkippedPast) =
                        (plan.ToAdd.Count, plan.SkippedReserved, plan.SkippedAlreadyBlocked, plan.SkippedPast);
                    break;
                case BulkCalendarAction.Open:
                    await PreviewOpenAsync(preview, rooms, start, end);
                    break;
                case BulkCalendarAction.MinStay:
                case BulkCalendarAction.MaxStay:
                    await PreviewNightsAsync(preview, rooms, days, row);
                    break;
                case BulkCalendarAction.ArrivalDeparture:
                case BulkCalendarAction.StopSell:
                    await PreviewDayFlagsAsync(preview, rooms, days, row);
                    break;
            }
            preview.Title = BulkCalendarText.Title(preview.RoomNames, start, end, today);
            preview.Summary = BulkCalendarText.Summary(preview);
            preview.Notes = BulkCalendarText.Notes(preview).ToList();
            allRooms.UnionWith(rooms);
            allDays.UnionWith(days);
            lines.Add(preview);
        }
        return new BulkCalendarPreview
        {
            Success = true, RoomCount = allRooms.Count, DayCount = allDays.Count, Lines = lines,
            Headline = $"{allRooms.Count} oda · {allDays.Count} gün"
        };
    }

    private async Task PreviewPriceAsync(BulkCalendarPreviewLine preview, IReadOnlyList<int> rooms, IReadOnlyDictionary<int, RoomInfo> info,
        DateTime start, DateTime end, decimal price, bool replaceSeasons)
    {
        var ids = rooms.ToList();
        var seasons = await _context.RoomPricings.AsNoTracking()
            .Where(p => ids.Contains(p.RoomId) && p.StartDate <= end && p.EndDate >= start)
            .Select(p => new { p.RoomId, p.StartDate, p.EndDate, p.Price })
            .ToListAsync();
        var old = new List<decimal>();
        foreach (var roomId in rooms)
            for (var day = start; day <= end; day = day.AddDays(1))
            {
                // Doluluk Takvimi ve fiyat hesabıyla aynı kural: o geceyi kapsayan sezon (bitiş dahil), yoksa odanın baz fiyatı.
                var season = seasons.FirstOrDefault(p => p.RoomId == roomId && p.StartDate.Date <= day && p.EndDate.Date >= day);
                old.Add(season?.Price ?? info[roomId].BasePrice);
                if (season != null) preview.SeasonNights++;
            }
        preview.Nights = old.Count;
        preview.Changes = old.Count(p => p != price);
        preview.OldPriceMin = old.Min();
        preview.OldPriceMax = old.Max();
        preview.NewPrice = price;
        preview.ReplacesSeasons = replaceSeasons && preview.SeasonNights > 0;
    }

    private async Task PreviewOpenAsync(BulkCalendarPreviewLine preview, IReadOnlyList<int> rooms, DateTime start, DateTime end)
    {
        var ids = rooms.ToList();
        var rangeEndExclusive = end.AddDays(1);
        var blocks = await _context.BlockedDates.AsNoTracking()
            .Where(b => ids.Contains(b.RoomId) && b.StartDate < rangeEndExclusive && b.EndDate > start)
            .Select(b => new { b.RoomId, b.StartDate, b.EndDate, b.Source })
            .ToListAsync();
        // Açma yalnız elle kapatılanları kaldırır (kayıttaki gece sayımı); kanal takviminden gelen kapatma kapalı kalır.
        preview.Changes = blocks.Where(b => b.Source == "Manual")
            .Sum(b => OverlapNights(b.StartDate.Date, b.EndDate.Date, start, rangeEndExclusive));
        foreach (var roomId in rooms)
            for (var day = start; day <= end; day = day.AddDays(1))
            {
                var next = day.AddDays(1);
                var here = blocks.Where(b => b.RoomId == roomId && b.StartDate < next && b.EndDate > day).ToList();
                if (here.Count > 0 && here.All(b => b.Source != "Manual")) preview.StaysClosed++;
            }
    }

    private async Task PreviewNightsAsync(BulkCalendarPreviewLine preview, IReadOnlyList<int> rooms, IReadOnlyList<DateTime> days,
        BulkCalendarRowDto row)
    {
        var isMin = row.Action == BulkCalendarAction.MinStay;
        // Kayıttaki gibi: en az gece 0/1/boş, en çok gece 0/boş = kural kalkar.
        int? next = isMin ? (row.MinNights is int min and > 1 ? min : null) : (row.MaxNights is int max and > 0 ? max : null);
        preview.NewNights = next;
        if (days.Count == 0) return;
        var (first, last) = (days[0], days[^1]);
        var ids = rooms.ToList();
        var rules = await _context.StayRestrictions.AsNoTracking()
            .Where(r => ids.Contains(r.RoomId) && r.StartDate <= last && r.EndDate >= first)
            .Select(r => new { r.RoomId, r.StartDate, r.EndDate, r.MinNights, r.MaxNights })
            .ToListAsync();
        var old = new List<int?>();
        foreach (var roomId in rooms)
            foreach (var day in days)
            {
                var rule = rules.FirstOrDefault(r => r.RoomId == roomId && r.StartDate.Date <= day && r.EndDate.Date >= day);
                int? current = isMin ? (rule != null && rule.MinNights > 1 ? rule.MinNights : null) : rule?.MaxNights;
                old.Add(current);
            }
        preview.Nights = old.Count;
        preview.Changes = old.Count(v => v != next);
        preview.OldNights = old.Distinct().OrderBy(v => v ?? 0).ToList();
    }

    private async Task PreviewDayFlagsAsync(BulkCalendarPreviewLine preview, IReadOnlyList<int> rooms, IReadOnlyList<DateTime> days,
        BulkCalendarRowDto row)
    {
        var stopSell = row.Action == BulkCalendarAction.StopSell;
        preview.ClosedToArrival = !stopSell && row.ClosedToArrival;
        preview.ClosedToDeparture = !stopSell && row.ClosedToDeparture;
        preview.StopSell = stopSell && row.StopSell;
        if (days.Count == 0) return;
        var (first, last) = (days[0], days[^1]);
        var ids = rooms.ToList();
        var existing = await _context.StayDayClosures.AsNoTracking()
            .Where(c => ids.Contains(c.RoomId) && c.Date >= first && c.Date <= last)
            .Select(c => new { c.RoomId, c.Date, c.ClosedToArrival, c.ClosedToDeparture, c.StopSell })
            .ToListAsync();
        foreach (var roomId in rooms)
            foreach (var day in days)
            {
                var current = existing.FirstOrDefault(c => c.RoomId == roomId && c.Date.Date == day);
                var on = current != null && (stopSell ? current.StopSell : current.ClosedToArrival || current.ClosedToDeparture);
                if (on) preview.CurrentlyOn++;
                var same = stopSell
                    ? (current?.StopSell ?? false) == preview.StopSell
                    : (current?.ClosedToArrival ?? false) == preview.ClosedToArrival && (current?.ClosedToDeparture ?? false) == preview.ClosedToDeparture;
                if (!same) preview.Changes++;
            }
        preview.Nights = rooms.Count * days.Count;
    }

    private sealed record RoomInfo(int Id, string Code, string Name, decimal BasePrice);

    private sealed record ValidRow(BulkCalendarRowDto Row, int Line, IReadOnlyList<int> Rooms, DateTime Start, DateTime End);

    private sealed record Validation(List<string> Errors, List<ValidRow> Valid, Dictionary<int, RoomInfo> Rooms, bool NeedsReplaceSeasons)
    {
        public static Validation Failed(string error) => new([error], [], [], false);
    }

    private async Task<IAsyncDisposable> AcquireChannexGateAsync()
    {
        var gate = new ChannexDatabaseLock(_context);
        await gate.AcquireAsync(CancellationToken.None);
        return gate;
    }

    /// <summary>
    /// Seçilen geceleri satışa kapatır: gün başına "Manual" bloke. Rezervasyonlu (iptal edilmemiş), zaten kapalı (her kaynak) ve
    /// geçmiş günler atlanır.
    /// </summary>
    private async Task<(int Blocked, int SkippedReserved, int SkippedAlreadyBlocked, int SkippedPast)> BlockAsync(
        IReadOnlyList<int> roomIds, DateTime startDate, DateTime endDate)
    {
        var plan = await PlanBlockAsync(roomIds, startDate, endDate);
        if (plan.ToAdd.Count > 0)
        {
            _context.BlockedDates.AddRange(plan.ToAdd);
            await _context.SaveChangesAsync();
        }
        return (plan.ToAdd.Count, plan.SkippedReserved, plan.SkippedAlreadyBlocked, plan.SkippedPast);
    }

    /// <summary>
    /// Kapatma planı (yazmaz): kapanacak gün başına "Manual" kayıtlar ve atlanan gece sayıları. Kayıt ve önizleme aynı kuralı kullanır.
    /// </summary>
    private async Task<(List<BlockedDate> ToAdd, int SkippedReserved, int SkippedAlreadyBlocked, int SkippedPast)> PlanBlockAsync(
        IReadOnlyList<int> roomIds, DateTime startDate, DateTime endDate)
    {
        var today = DateTime.Today;
        var rangeStart = startDate.Date;
        var rangeEndExclusive = endDate.Date.AddDays(1);
        int skippedReserved = 0, skippedAlready = 0, skippedPast = 0;
        var toAdd = new List<BlockedDate>();

        foreach (var roomId in roomIds.Distinct())
        {
            var existingBlocks = await _context.BlockedDates
                .Where(b => b.RoomId == roomId && b.StartDate < rangeEndExclusive && b.EndDate > rangeStart)
                .Select(b => new { b.StartDate, b.EndDate })
                .ToListAsync();
            var reservations = await _context.Reservations
                .Where(r => r.RoomId == roomId && r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow
                    && r.CheckInDate < rangeEndExclusive && r.CheckOutDate > rangeStart)
                .Select(r => new { r.CheckInDate, r.CheckOutDate })
                .ToListAsync();

            for (var d = rangeStart; d < rangeEndExclusive; d = d.AddDays(1))
            {
                if (d < today) { skippedPast++; continue; }
                var dayEnd = d.AddDays(1);
                if (existingBlocks.Any(b => b.StartDate < dayEnd && b.EndDate > d)) { skippedAlready++; continue; }
                if (reservations.Any(r => r.CheckInDate < dayEnd && r.CheckOutDate > d)) { skippedReserved++; continue; }
                toAdd.Add(new BlockedDate
                {
                    RoomId = roomId, StartDate = d, EndDate = dayEnd, Source = "Manual",
                    ExternalId = $"Manual_{roomId}_{d:yyyyMMdd}", Notes = "Toplu güncelleme (admin).", CreatedAt = DateTime.Now
                });
            }
        }
        return (toAdd, skippedReserved, skippedAlready, skippedPast);
    }

    /// <summary>
    /// Seçilen geceleri satışa açar: yalnız "Manual" blokeler (Booking/Airbnb iCal ve kanal blokelerine dokunulmaz). Tamamen kapsanan
    /// silinir, bir ucu taşan kısaltılır, iki ucu taşan ikiye bölünür (not ve kaynak korunur). Açılan gece sayısını döner.
    /// </summary>
    private async Task<int> UnblockAsync(IReadOnlyList<int> roomIds, DateTime startDate, DateTime endDate)
    {
        var rangeStart = startDate.Date;
        var rangeEndExclusive = endDate.Date.AddDays(1);
        var ids = roomIds.Distinct().ToList();
        var overlapping = await _context.BlockedDates
            .Where(b => ids.Contains(b.RoomId) && b.Source == "Manual"
                && b.StartDate < rangeEndExclusive && b.EndDate > rangeStart)
            .ToListAsync();
        if (overlapping.Count == 0) return 0;

        var opened = 0;
        foreach (var b in overlapping)
        {
            var start = b.StartDate.Date;
            var end = b.EndDate.Date;
            opened += OverlapNights(start, end, rangeStart, rangeEndExclusive);
            var keepBefore = start < rangeStart;
            var keepAfter = end > rangeEndExclusive;
            if (keepBefore && keepAfter)
            {
                _context.BlockedDates.Add(new BlockedDate
                {
                    RoomId = b.RoomId, StartDate = rangeEndExclusive, EndDate = b.EndDate, Source = b.Source,
                    Notes = b.Notes, CreatedAt = DateTime.Now
                });
                b.EndDate = rangeStart;
            }
            else if (keepBefore) b.EndDate = rangeStart;
            else if (keepAfter) b.StartDate = rangeEndExclusive;
            else _context.BlockedDates.Remove(b);
        }
        await _context.SaveChangesAsync();
        return opened;
    }

    /// <summary>[start, end) kapatmasının [rangeStart, rangeEndExclusive) aralığına düşen gece sayısı.</summary>
    private static int OverlapNights(DateTime start, DateTime end, DateTime rangeStart, DateTime rangeEndExclusive) =>
        ((end < rangeEndExclusive ? end : rangeEndExclusive) - (start > rangeStart ? start : rangeStart)).Days;

    /// <summary>
    /// Kayıtlı sezonlardan [start, end] gecelerini (bitiş dahil) çıkarır: tamamen kapsanan silinir, bir ucu taşan kısaltılır,
    /// iki ucu taşan ikiye bölünür (ad ve fiyat korunur). Değişen sezon sayısını döner.
    /// </summary>
    private async Task<int> ReleaseNightsAsync(int roomId, DateTime start, DateTime end)
    {
        var overlapping = await _context.RoomPricings
            .Where(p => p.RoomId == roomId && p.StartDate <= end && p.EndDate >= start)
            .ToListAsync();
        foreach (var p in overlapping)
        {
            var keepBefore = p.StartDate.Date < start;
            var keepAfter = p.EndDate.Date > end;
            if (keepBefore && keepAfter)
            {
                _context.RoomPricings.Add(new RoomPricing
                {
                    RoomId = roomId, StartDate = end.AddDays(1), EndDate = p.EndDate, Price = p.Price, SeasonName = p.SeasonName
                });
                p.EndDate = start.AddDays(-1);
            }
            else if (keepBefore) p.EndDate = start.AddDays(-1);
            else if (keepAfter) p.StartDate = end.AddDays(1);
            else _context.RoomPricings.Remove(p);
        }
        if (overlapping.Count > 0) await _context.SaveChangesAsync();
        return overlapping.Count;
    }

    private static string Describe(RoomPricing p) =>
        $"{(string.IsNullOrWhiteSpace(p.SeasonName) ? "adsız" : p.SeasonName)} {p.StartDate.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture)}–{p.EndDate.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture)}";
}
