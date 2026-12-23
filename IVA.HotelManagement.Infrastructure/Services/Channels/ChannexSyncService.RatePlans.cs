using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services.Channels;

/// <summary>Satılan plan senkronu: hatalar (oluşturma/uzlaştırma/geri okuma) ve bilgi notları (ör. bağlı OTA kanalı nedeniyle yazılmayan ad).</summary>
public sealed record ChannexSoldPlanResult(IReadOnlyList<string> Errors, IReadOnlyList<string> Notes);

/// <summary>
/// OTA'da satılan IVA fiyat planları (docs/RATE_PLAN_BOARD_TYPES.md §9). "Kanal yöneticisinde (OTA) sat" işaretli her aktif
/// plan, eşlenmiş her Channex oda tipinde ayrı bir rate plan olur: sell_mode=per_person (Standart'la aynı kişi seçenekleri),
/// rate_mode=manual, TRY, başlık "Oda tipi — Plan adı", meal_type planın etkin pansiyon tipinden. Derived plan kullanılmaz;
/// fiyatı IVA misafir sitesiyle aynı yüzde ve yuvarlamayla hesaplar. Standart plan (ChannelRoomType) hiç değişmez.
/// </summary>
public sealed partial class ChannexSyncService
{
    /// <summary>Plan eşlemesi oluşturulamadı/uzlaştırılamadı ya da içerik otomatik yazılamadı (referans "tipId:planId").</summary>
    public const string RatePlanMappingIssue = "rate_plan_mapping";
    /// <summary>Kayıtlı satılan planın Channex karşılığı yok ya da yapısı uygun değil; o plana fiyat/kısıt gönderilmez (referans uzak plan kimliği).</summary>
    public const string SoldPlanStructureIssue = "rate_plan_structure";

    private const string PlanTitleSeparator = " — ";

    /// <summary>Planın Channex başlığı: oda tipi adı + plan adı. Aynı oda tipinde aynı adlı iki satılan plan varsa ikisine de
    /// "#kimlik" eklenir (Channex başlığı property içinde tekil olmalı).</summary>
    public static string SoldPlanTitle(ChannelRoomType type, RatePlan plan, IEnumerable<RatePlan> soldPlans)
    {
        var name = plan.Name.Trim();
        var duplicate = soldPlans.Any(p => p.Id != plan.Id && string.Equals(p.Name.Trim(), name, StringComparison.CurrentCultureIgnoreCase));
        var title = type.Title.Trim() + PlanTitleSeparator + name + (duplicate ? $" #{plan.Id}" : "");
        return Cut(title, 255);
    }

    /// <summary>Planın <c>meal_type</c> değeri: planın tipi, boşsa odanın Standart tipi (BoardTypes.Effective). Tipteki odaların
    /// kahvaltı ayarı farklıysa ve plan tipi boşsa belirsizdir: "none".</summary>
    public static string SoldPlanMealType(RatePlan plan, IReadOnlyList<Room> members)
    {
        if (plan.BoardType is { } board) return BoardTypes.ChannexMealType(board);
        var boards = members.Select(r => BoardTypes.Effective(null, r.PriceIncludesBreakfast)).Distinct().ToList();
        return boards.Count == 1 ? BoardTypes.ChannexMealType(boards[0]) : "none";
    }

    public static string PairReference(ChannelRoomType type, int ratePlanId) => $"{type.Id}:{ratePlanId}";

    private sealed record SoldPlanWork(ChannelRoomType Type, RatePlan Plan, string Title, string MealType, ChannelRoomTypeRatePlan? Mapping);

    /// <summary>
    /// Satılan planların Channex karşılıklarını oluşturur, belirsiz oluşturmayı uzlaştırır ve ad/pansiyon tipini yazar.
    /// <paramref name="automatic"/>: worker turu; yalnız veritabanında iş görülürse Channex'e gider ve açık uyarısı olan çifti
    /// tekrar denemez (her dakika aynı 422'yi üretmesin). Operatör içerik senkronu (<c>automatic=false</c>) her zaman dener ve
    /// Channex'te silinmiş planı yeniden oluşturur. Ad/pansiyon tipi değişikliği bağlı OTA kanalı varken yazılmaz (Standart
    /// meal_type yazıcısıyla aynı kural); uyarı açılır. Uzak plan hiçbir zaman silinmez. Hatalar uyarı olarak kaydedilir ve
    /// metin listesi döner. Çağıran Channex kilidini tutar.
    /// </summary>
    public async Task<ChannexSoldPlanResult> ReconcileSoldRatePlansAsync(ChannelConnection connection, bool automatic, CancellationToken ct)
    {
        var propertyId = Guid.Parse(Options.PropertyId).ToString("D");
        var types = await db.ChannelRoomTypes.Include(t => t.Members).ThenInclude(m => m.Room)
            .Where(t => t.IsActive && t.ChannelPropertyMapping.ChannelConnectionId == connection.Id
                && t.ChannelPropertyMapping.ExternalPropertyId == propertyId
                && t.ExternalRoomTypeId != null && t.ExternalRatePlanId != null
                && !t.RoomTypeCreatePending && !t.RatePlanCreatePending)
            .OrderBy(t => t.Id).ToListAsync(ct);
        var typeIds = types.Select(t => t.Id).ToList();
        var mappings = await db.ChannelRoomTypeRatePlans.Where(m => typeIds.Contains(m.ChannelRoomTypeId)).ToListAsync(ct);
        var plans = await db.RatePlans.AsNoTracking().OrderBy(p => p.SortOrder).ThenBy(p => p.Id).ToListAsync(ct);
        var sold = plans.Where(p => p.IsActive && p.SellOnChannels).ToList();
        var openIssues = await db.ChannelSyncIssues.Where(i => i.ChannelConnectionId == connection.Id
            && i.IssueType == RatePlanMappingIssue && !i.IsResolved).ToListAsync(ct);

        // Yalnız veritabanından: yapılacak iş (oluşturma, uzlaştırma, ad/pansiyon tipi farkı).
        var work = new List<SoldPlanWork>();
        foreach (var type in types)
        {
            var members = ActiveMembers(type);
            if (members.Count == 0 || !IsSoldPlanCapable(members)) continue;
            foreach (var plan in sold)
            {
                var mapping = mappings.SingleOrDefault(m => m.ChannelRoomTypeId == type.Id && m.RatePlanId == plan.Id);
                var title = SoldPlanTitle(type, plan, sold);
                var meal = SoldPlanMealType(plan, members);
                if (mapping == null || mapping.CreatePending || mapping.ExternalRatePlanId == null
                    || mapping.Title != title || mapping.MealType != meal || !automatic)
                    work.Add(new(type, plan, title, meal, mapping));
            }
        }
        // İşi kalmayan çiftin uyarısı kendiliğinden kapanır (ör. plan adı geri alındı, işaret kaldırıldı).
        var pending = work.Select(w => PairReference(w.Type, w.Plan.Id)).ToHashSet(StringComparer.Ordinal);
        foreach (var issue in openIssues.Where(i => !pending.Contains(i.ExternalReference ?? "")))
        { issue.IsResolved = true; issue.ResolvedAt = DateTime.UtcNow; }
        // Belirsiz oluşturmanın uzlaştırması hiç POST göndermez; uyarı açık olsa da her turda kanıtla yeniden denenir.
        if (automatic)
            work = work.Where(w => w.Mapping?.CreatePending == true
                || openIssues.All(i => i.IsResolved || i.ExternalReference != PairReference(w.Type, w.Plan.Id))).ToList();
        if (work.Count == 0)
        {
            await db.SaveChangesAsync(ct);
            return new([], []);
        }

        var property = await PropertyAsync(ct);
        var inventory = await client.GetInventoryAsync(Options.Environment, Options.ApiKey, property, ct);
        var heldPlans = (await db.ChannelSyncIssues.AsNoTracking()
                .Where(i => i.ChannelConnectionId == connection.Id && i.IssueType == ObpConversionIssue && !i.IsResolved && i.ExternalReference != null)
                .Select(i => i.ExternalReference!).ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();
        var notes = new List<string>();
        var failedReferences = new HashSet<string>(StringComparer.Ordinal);
        var touched = new List<SoldPlanWork>();
        int? connectedChannels = null;

        async Task FailAsync(SoldPlanWork item, string message, ChannelSyncIssueSeverity severity = ChannelSyncIssueSeverity.Error)
        {
            (severity == ChannelSyncIssueSeverity.Error ? errors : notes).Add(message);
            var reference = PairReference(item.Type, item.Plan.Id);
            failedReferences.Add(reference);
            var open = openIssues.FirstOrDefault(i => !i.IsResolved && i.ExternalReference == reference);
            if (open != null) { open.Message = Cut(message, 2000); open.Severity = severity; }
            else
            {
                open = new ChannelSyncIssue { ChannelConnectionId = connection.Id, IssueType = RatePlanMappingIssue,
                    ExternalReference = reference, Severity = severity, Message = Cut(message, 2000) };
                db.ChannelSyncIssues.Add(open);
                openIssues.Add(open);
            }
            await db.SaveChangesAsync(ct);
        }

        foreach (var item in work)
        {
            var type = item.Type;
            var leader = ActiveMembers(type)[0];
            var label = $"{TypeLabel(type)} / {item.Plan.Name}";
            try
            {
                var mapping = item.Mapping;
                // Operatör senkronu: Channex'te silinmiş planın eşlemesi bırakılır ve yeniden oluşturulur (OTA eşlemesi zaten kopmuştur).
                if (!automatic && mapping is { CreatePending: false, ExternalRatePlanId: { } deletedId }
                    && inventory.RatePlans.All(p => p.Id != deletedId))
                {
                    await SupersedeStaleJobsAsync(connection.Id, [deletedId], ct);
                    mapping.ExternalRatePlanId = null;
                    mapping.Title = null;
                    mapping.MealType = null;
                    await db.SaveChangesAsync(ct);
                }
                if (mapping == null || mapping is { CreatePending: false, ExternalRatePlanId: null })
                {
                    if (inventory.RatePlans.Any(p => string.Equals(p.Title.Trim(), item.Title.Trim(), StringComparison.CurrentCultureIgnoreCase)))
                    {
                        await FailAsync(item, $"{label}: Channex'te \"{item.Title}\" adlı bir fiyat planı zaten var. IVA bu kaydı sahiplenmez; " +
                            "Channex'teki planı yeniden adlandırın ya da IVA plan adını değiştirin, sonra içeriği yeniden senkronize edin. Yeni plan gönderilmedi.");
                        continue;
                    }
                    if (mapping == null)
                    {
                        mapping = new ChannelRoomTypeRatePlan { ChannelRoomTypeId = type.Id, RatePlanId = item.Plan.Id };
                        db.ChannelRoomTypeRatePlans.Add(mapping);
                        mappings.Add(mapping);
                    }
                    await CreateSoldPlanAsync(mapping, type, item, leader, inventory, property, ct);
                    touched.Add(item with { Mapping = mapping });
                    continue;
                }
                if (mapping.CreatePending)
                {
                    await ReconcilePendingSoldPlanAsync(mapping, type, item, inventory, ct);
                    touched.Add(item with { Mapping = mapping });
                    continue;
                }
                var remote = inventory.RatePlans.SingleOrDefault(p => p.Id == mapping.ExternalRatePlanId);
                if (remote == null)
                {
                    await FailAsync(item, $"{label}: kayıtlı Channex fiyat planı ({mapping.ExternalRatePlanId}) bulunamadı. Bu plana fiyat gönderilmiyor; " +
                        "'İçeriği senkronize et' ile yeniden oluşturun ve OTA eşlemesini yenileyin.");
                    continue;
                }
                if (remote.RoomTypeId != type.ExternalRoomTypeId || remote.SellMode != PerPerson || remote.RateMode != Manual
                    || !string.IsNullOrEmpty(remote.Currency) && remote.Currency != "TRY")
                {
                    await FailAsync(item, $"{label}: Channex fiyat planı IVA'nın kişi başı manuel TRY planı değil ya da başka oda tipine bağlı; otomatik düzeltilmedi.");
                    continue;
                }
                var contentDiff = remote.Title != item.Title || remote.MealType != item.MealType;
                var optionsBad = !IsTargetPlan(remote, leader) && !heldPlans.Contains(remote.Id);
                var writeContent = false;
                if (contentDiff)
                {
                    connectedChannels ??= await client.GetConnectedChannelCountAsync(Options.Environment, Options.ApiKey, property, ct);
                    writeContent = connectedChannels == 0;
                }
                if (writeContent || optionsBad)
                {
                    var attributes = PlanAttributes(property, remote.RoomTypeId, writeContent ? item.Title : remote.Title, PerPerson);
                    if (writeContent) attributes["meal_type"] = item.MealType;
                    if (optionsBad) attributes["options"] = OptionPayload(leader, remote.Options);
                    var response = await client.SendAsync(Options.Environment, HttpMethod.Put, $"rate_plans/{remote.Id}", Options.ApiKey,
                        new { rate_plan = attributes }, ct);
                    if (ResponseId(response) != remote.Id)
                        throw new ChannexStagingException("Channex fiyat planı güncellemesi beklenmeyen bir kayıt döndürdü.");
                    touched.Add(item);
                }
                mapping.Title = writeContent ? item.Title : remote.Title;
                mapping.MealType = writeContent ? item.MealType : remote.MealType;
                await db.SaveChangesAsync(ct);
                if (contentDiff && !writeContent)
                    await FailAsync(item, $"{label}: plan adı veya pansiyon tipi değişti, ancak property'de bağlı OTA kanalı olduğu için Channex'e " +
                        $"otomatik yazılmadı (beklenen başlık \"{item.Title}\", meal_type \"{item.MealType}\"). Fiyat ve kısıtlar gönderilmeye devam eder. " +
                        "Kanal öğün eşlemesini kontrol edip Channex'te elle güncelleyin.", ChannelSyncIssueSeverity.Warning);
            }
            catch (ChannexStagingException ex) when (!ex.IsLockBusy)
            {
                await FailAsync(item, $"{label}: {ex.Message}");
            }
            catch (HttpRequestException)
            {
                await FailAsync(item, $"{label}: Channex'e erişilemedi; fiyat planı işlemi tamamlanamadı. Sonraki turda yeniden denenecek.");
            }
        }

        if (touched.Count > 0)
        {
            var readback = await client.GetInventoryAsync(Options.Environment, Options.ApiKey, property, ct);
            foreach (var item in touched)
            {
                var mapping = item.Mapping ?? mappings.Single(m => m.ChannelRoomTypeId == item.Type.Id && m.RatePlanId == item.Plan.Id);
                if (mapping.ExternalRatePlanId == null) continue;
                var leader = ActiveMembers(item.Type)[0];
                var plan = readback.RatePlans.SingleOrDefault(p => p.Id == mapping.ExternalRatePlanId);
                var label = $"{TypeLabel(item.Type)} / {item.Plan.Name}";
                if (plan == null || plan.RoomTypeId != item.Type.ExternalRoomTypeId || plan.SellMode != PerPerson || plan.RateMode != Manual
                    || plan.Title != mapping.Title || mapping.MealType != null && plan.MealType != mapping.MealType)
                {
                    await FailAsync(item, $"{label}: Channex fiyat planı geri okuma kontrolünü geçemedi.");
                    continue;
                }
                mapping.CreatePending = false;
                mapping.CreateBaselineJson = null;
                mapping.CreateSignature = null;
                if (IsTargetPlan(plan, leader)) await ResolveObpConversionIssueAsync(connection.Id, plan.Id, ct);
                else errors.Add(await RecordIncompletePersonPlanAsync(connection.Id, item.Type, leader, plan, null, ct));
            }
        }
        // Bu turda sorunsuz işlenen çiftin eski uyarısı kapanır.
        foreach (var issue in openIssues.Where(i => !i.IsResolved && i.ExternalReference is { } reference
                     && work.Any(w => PairReference(w.Type, w.Plan.Id) == reference) && !failedReferences.Contains(reference)))
        { issue.IsResolved = true; issue.ResolvedAt = DateTime.UtcNow; }
        await db.SaveChangesAsync(ct);
        return new(errors, notes);
    }

    // Kişi başı plan 1..Kapasite seçenek ister; Channex en çok 18 kabul eder. Karışık tip Standart'ta zaten reddedilir.
    private static bool IsSoldPlanCapable(IReadOnlyList<Room> members)
    {
        var leader = members[0];
        return leader.Capacity is >= 1 and <= 18 && leader.BaseGuestCount >= 1
            && members.All(r => r.Capacity == leader.Capacity && r.BaseGuestCount == leader.BaseGuestCount && r.ExtraGuestPrice == leader.ExtraGuestPrice);
    }

    private async Task CreateSoldPlanAsync(ChannelRoomTypeRatePlan mapping, ChannelRoomType type, SoldPlanWork item, Room leader,
        ChannexInventory before, ChannexTestProperty property, CancellationToken ct)
    {
        var roomTypeId = type.ExternalRoomTypeId!;
        // Standart planla aynı kanıt kuralı: POST'tan ÖNCE baseline + imza kalıcı yazılır; yanıt kaybolursa körlemesine tekrar POST yok.
        mapping.CreatePending = true;
        mapping.CreateBaselineJson = JsonSerializer.Serialize(before.RatePlans.Select(r => r.Id).ToArray());
        mapping.CreateSignature = RateSignature(roomTypeId, item.Title);
        mapping.Title = item.Title;
        mapping.MealType = item.MealType;
        await db.SaveChangesAsync(ct);
        var attributes = new Dictionary<string, object>
        {
            ["property_id"] = property.Id, ["room_type_id"] = roomTypeId, ["title"] = item.Title,
            ["currency"] = "TRY", ["sell_mode"] = PerPerson, ["rate_mode"] = Manual,
            ["meal_type"] = item.MealType, ["options"] = OptionPayload(leader, null)
        };
        try
        {
            var response = await client.SendAsync(Options.Environment, HttpMethod.Post, "rate_plans", Options.ApiKey,
                new { rate_plan = attributes }, ct);
            mapping.ExternalRatePlanId = ResponseId(response);
            await db.SaveChangesAsync(ct);
        }
        catch (ChannexStagingException ex) when (ex.IsKnownRejected)
        {
            ClearSoldPlanPending(mapping); // kesin 4xx: oluşturma olmadı
            mapping.Title = null;
            mapping.MealType = null;
            await db.SaveChangesAsync(ct);
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or ChannexStagingException
            || ex is TaskCanceledException && !ct.IsCancellationRequested
            || ex is KeyNotFoundException or ArgumentException or InvalidOperationException or DbUpdateException)
        {
            try
            {
                var after = await client.GetInventoryAsync(Options.Environment, Options.ApiKey, property, ct);
                var candidates = await OwnedSoldPlanCandidatesAsync(mapping, after, ct);
                if (candidates.Count == 1)
                {
                    mapping.ExternalRatePlanId = candidates[0].Id;
                    await db.SaveChangesAsync(ct);
                    return;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* kalıcı bekleyen işaret ve kanıt kalır; sonraki kontrollü tur uzlaştırır */ }
            throw new ChannexStagingException("Channex fiyat planı oluşturma sonucu belirsiz. Tekrar POST gönderilmedi; sonraki senkron kanıtla uzlaştırır.");
        }
    }

    private async Task ReconcilePendingSoldPlanAsync(ChannelRoomTypeRatePlan mapping, ChannelRoomType type, SoldPlanWork item,
        ChannexInventory inventory, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(mapping.ExternalRatePlanId)
            && inventory.RatePlans.Any(r => r.Id == mapping.ExternalRatePlanId && r.RoomTypeId == type.ExternalRoomTypeId))
            return;
        var candidates = await OwnedSoldPlanCandidatesAsync(mapping, inventory, ct);
        if (candidates.Count == 1)
        {
            mapping.ExternalRatePlanId = candidates[0].Id;
            await db.SaveChangesAsync(ct);
            return;
        }
        var reason = string.IsNullOrWhiteSpace(mapping.CreateBaselineJson) || string.IsNullOrWhiteSpace(mapping.CreateSignature)
            ? "kanıt kaydı yok" : $"{candidates.Count} kesin aday";
        throw new ChannexStagingException($"belirsiz fiyat planı oluşturma sonucu otomatik uzlaştırılamadı ({reason}). Yeni kayıt gönderilmedi; Channex'te \"{item.Title}\" planını kontrol edin.");
    }

    // Baseline'da olmayan, imzası (oda tipi + başlık) tutan ve başka bir yerel eşlemenin sahiplenmediği kayıt bizimdir.
    private async Task<List<ChannexTestRatePlan>> OwnedSoldPlanCandidatesAsync(ChannelRoomTypeRatePlan mapping, ChannexInventory inventory, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(mapping.CreateBaselineJson) || string.IsNullOrWhiteSpace(mapping.CreateSignature))
            return [];
        var baseline = (JsonSerializer.Deserialize<string[]>(mapping.CreateBaselineJson) ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var claimed = (await db.ChannelRoomTypes.AsNoTracking().Where(t => t.ExternalRatePlanId != null).Select(t => t.ExternalRatePlanId!).ToListAsync(ct))
            .Concat(await db.ChannelRoomTypeRatePlans.AsNoTracking().Where(m => m.Id != mapping.Id && m.ExternalRatePlanId != null)
                .Select(m => m.ExternalRatePlanId!).ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return inventory.RatePlans.Where(r => !baseline.Contains(r.Id) && !claimed.Contains(r.Id)
            && RateSignatureMatches(r, mapping.CreateSignature) && r.SellMode == PerPerson).ToList();
    }

    private static void ClearSoldPlanPending(ChannelRoomTypeRatePlan mapping)
    { mapping.CreatePending = false; mapping.CreateBaselineJson = null; mapping.CreateSignature = null; }

    /// <summary>Oda tipi Channex'te yeniden oluşturulunca/başka uzak kayda bağlanınca eski satılan planlar geçersizdir: uzak
    /// kimlikler boşaltılır (satır ve IVA plan bağı kalır), dönen eski kimliklerin kuyruk işleri çağıranda geçersiz kılınır.</summary>
    private async Task<List<string>> ResetSoldPlansAsync(int roomTypeId, CancellationToken ct)
    {
        var stale = new List<string>();
        foreach (var mapping in await db.ChannelRoomTypeRatePlans.Where(m => m.ChannelRoomTypeId == roomTypeId).ToListAsync(ct))
        {
            if (mapping.ExternalRatePlanId is { } id) stale.Add(id);
            mapping.ExternalRatePlanId = null;
            mapping.Title = null;
            mapping.MealType = null;
            ClearSoldPlanPending(mapping);
        }
        return stale;
    }

    /// <summary>
    /// Bir oda tipinin satılan plan günleri. Standart günlerden türetilir (stok taşımaz). Plan satışta değilse (işaret yok,
    /// pasif, silinmiş) ya da Channex planı kişi seçeneklerini tam taşımıyorsa plan kapalıdır: fiyat yok, stop_sell=true.
    /// Uzak plan yoksa/yapısı uygun değilse hiçbir şey gönderilmez ve kimliği <paramref name="problems"/> listesine eklenir.
    /// </summary>
    private static IEnumerable<ChannexDay> SoldPlanDays(ChannelRoomType type, Room leader, IReadOnlyList<ChannexDay> standardDays,
        IEnumerable<ChannelRoomTypeRatePlan> mappings, IReadOnlyDictionary<int, RatePlan> plans, ChannexInventory remote, List<string> problems)
    {
        foreach (var mapping in mappings.Where(m => m.ChannelRoomTypeId == type.Id && !m.CreatePending && m.ExternalRatePlanId != null)
                     .OrderBy(m => m.RatePlanId))
        {
            var remotePlan = remote.RatePlans.SingleOrDefault(p => p.Id == mapping.ExternalRatePlanId);
            if (remotePlan == null || remotePlan.RoomTypeId != type.ExternalRoomTypeId || remotePlan.SellMode != PerPerson
                || remotePlan.RateMode != Manual || !string.IsNullOrEmpty(remotePlan.Currency) && remotePlan.Currency != "TRY")
            {
                problems.Add(mapping.ExternalRatePlanId!);
                continue;
            }
            plans.TryGetValue(mapping.RatePlanId, out var plan);
            var closed = plan is not { IsActive: true, SellOnChannels: true } || !HasOccupancyOptions(remotePlan, leader);
            foreach (var day in standardDays)
                yield return ChannexAri.PlanDay(day, remotePlan.Id, mapping.RatePlanId, plan?.AdjustmentPercent ?? 0m, closed);
        }
    }
}
