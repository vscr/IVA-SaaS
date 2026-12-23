using System.Globalization;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace IVA.HotelManagement.Infrastructure.Services.Channels;

public enum ChannexContentState
{
    New,
    Healthy,
    RoomTypeMissing,
    RatePlanMissing,
    ReconciliationRequired,
    Mismatch
}

/// <summary>OccupancyPricingNote: set when a recreated per_person plan could not keep all occupancy options;
/// its immutable sell mode is retained and prices remain held.</summary>
public sealed record ChannexContentRepairResult(ChannexContentState PreviousState, string RoomTypeId,
    string RatePlanId, bool Changed, string? OccupancyPricingNote = null);

/// <summary>Informational notes from the content sync.</summary>
public sealed record ChannexContentSyncResult(IReadOnlyList<string> Notes);

/// <summary>A reviewed remote record offered for controlled manual mapping of a pending create.</summary>
public sealed record ChannexRemoteCandidate(string RemoteId, string Kind, string Summary);

/// <summary>Which parts of a pending type still need a controlled manual binding, with reviewed candidates.</summary>
public sealed record ChannexPendingBinding(bool NeedsRoomBinding, bool NeedsRateBinding, IReadOnlyList<ChannexRemoteCandidate> Candidates);

/// <summary>RatePlanRepairRequired: the room was bound but its plan is gone; run "Yeniden oluştur" for the plan.</summary>
public sealed record ChannexBindResult(bool RatePlanRepairRequired);

/// <summary>FullPrimary: her şey tam doğrulandı; kişi başı (per_person) planlarda Channex okumada yalnız ana kişi sayısının
/// fiyatını tek fiyat olarak döndürdüğü için o fiyat doğrulandı, diğer kişi fiyatları gönderildi ama API'den okunamıyor.</summary>
public enum ChannexReadbackStatus { Full, Partial, Failed, FullPrimary }

/// <summary>Read-back verdict. Summary is the errors (Failed) or the note (Partial, FullPrimary); null when Full.</summary>
public sealed record ChannexReadbackResult(ChannexReadbackStatus Status, IReadOnlyList<string> Errors, IReadOnlyList<string> Notes)
{
    /// <summary><see cref="ChannexReadbackStatus.FullPrimary"/> durumunun kalıcı anahtarı (LastReadbackStatus varchar(20)).</summary>
    public const string FullPrimaryKey = "full_primary";

    public ChannexReadbackDetails? Details { get; init; }
    public string? Summary => Status switch
    {
        ChannexReadbackStatus.Failed => string.Join("; ", Errors),
        ChannexReadbackStatus.Partial or ChannexReadbackStatus.FullPrimary => string.Join(" ", Notes),
        _ => null
    };
    public string StatusKey => Status == ChannexReadbackStatus.FullPrimary ? FullPrimaryKey : Status.ToString().ToLowerInvariant();

    /// <summary>Geri okuma doğrulanmış sayılır: "full" ya da "full_primary".</summary>
    public static bool IsVerified(string? statusKey) => statusKey is "full" or FullPrimaryKey;
}

public sealed partial class ChannexSyncService(ApplicationDbContext db, ChannexStagingClient client, IOptions<ChannexOptions> settings)
{
    public ChannexOptions Options => settings.Value;

    /// <summary>Open while a per_person plan lacks required occupancy options; holds option retries until reviewed.</summary>
    public const string ObpConversionIssue = "obp_conversion";
    public const string SaleHoldIssue = "sale_hold";

    public async Task<ChannelConnection> ConnectionAsync(CancellationToken ct)
    {
        var connection = await FindConnectionAsync(ct);
        if (connection == null) return await AddConnectionAsync((await PropertyAsync(ct)).Title, ct);
        await VerifyConnectionPropertyAsync(connection, ct);
        return connection;
    }

    // An activated property can lose API access before its first sync. Keep a local record for health
    // in that case, but still verify the property/currency before processing any booking or ARI.
    internal async Task<ChannelConnection> PrepareRuntimeConnectionAsync(CancellationToken ct) =>
        await FindConnectionAsync(ct) ?? await AddConnectionAsync(null, ct);

    private async Task<ChannelConnection?> FindConnectionAsync(CancellationToken ct)
    {
        Options.Validate();
        var propertyId = Guid.Parse(Options.PropertyId).ToString("D");
        // One connection record per environment: remote ids, queued jobs and inbox of Staging and Production never mix.
        var baseUrl = ChannexStagingClient.BaseUrlFor(Options.Environment);
        return await db.ChannelConnections.Include(c => c.Properties)
            .SingleOrDefaultAsync(c => c.ProviderCode == ChannexStagingMappingService.ProviderCode && c.ApiBaseUrl == baseUrl
                && c.Properties.Any(p => p.ExternalPropertyId == propertyId), ct);
    }

    private async Task<ChannelConnection> AddConnectionAsync(string? propertyName, CancellationToken ct)
    {
        var propertyId = Guid.Parse(Options.PropertyId).ToString("D");
        var connection = new ChannelConnection { ProviderCode = ChannexStagingMappingService.ProviderCode, DisplayName = $"Channex {Options.Environment} {propertyId}",
            ApiBaseUrl = ChannexStagingClient.BaseUrlFor(Options.Environment), IsEnabled = false,
            Properties = [new ChannelPropertyMapping { ExternalPropertyId = propertyId,
                PropertyName = propertyName == null ? propertyId : Cut(propertyName, 200), IsActive = propertyName != null }] };
        db.ChannelConnections.Add(connection);
        await db.SaveChangesAsync(ct);
        return connection;
    }

    internal async Task VerifyConnectionPropertyAsync(ChannelConnection connection, CancellationToken ct)
    {
        var propertyId = Guid.Parse(Options.PropertyId).ToString("D");
        var mapping = connection.Properties.Single(p => p.ExternalPropertyId == propertyId);
        if (mapping.IsActive) return;
        var property = await PropertyAsync(ct);
        mapping.PropertyName = Cut(property.Title, 200);
        mapping.IsActive = true;
        await db.SaveChangesAsync(ct);
    }

    public async Task<ChannexTestProperty> PropertyAsync(CancellationToken ct)
    {
        Options.Validate();
        var properties = await client.GetPropertiesAsync(Options.Environment, Options.ApiKey, ct);
        var property = properties.SingleOrDefault(p => p.Id == Guid.Parse(Options.PropertyId).ToString("D"))
            ?? throw new ChannexStagingException("Yapılandırılmış test oteli API anahtarıyla erişilemiyor.");
        if (property.Currency != "TRY") throw new ChannexStagingException("IVA fiyat kaynağı TL/TRY. Test otelinin para birimi TRY olmalıdır.");
        return property;
    }

    // Every active IVA room must belong to exactly one active channel room type. Rooms not yet grouped
    // get a size-1 type (preserving the historical 1:1 behaviour); the admin can merge rooms into a
    // shared type later. Aggregation is opt-in and lives only in the channel layer.
    public async Task EnsureRoomTypesAsync(ChannelPropertyMapping property, CancellationToken ct)
    {
        var activeRooms = await db.Rooms.Where(r => r.IsActive).OrderBy(r => r.RoomCode).ToListAsync(ct);
        foreach (var room in activeRooms) ValidateLocalRoom(room);
        var existingTypes = await db.ChannelRoomTypes.Include(t => t.Members).ThenInclude(m => m.Room)
            .Where(t => t.IsActive && t.ChannelPropertyMappingId == property.Id).ToListAsync(ct);
        var titleChanged = false;
        foreach (var type in existingTypes)
        {
            var members = type.Members.Where(m => m.IsActive && m.Room.IsActive).ToList();
            titleChanged |= NormalizeLegacyAutomaticTitle(type, members.Select(m => m.Room).ToList());
        }
        var mappedRoomIds = (await db.ChannelRoomTypeMembers
            .Where(m => m.IsActive && m.ChannelRoomType.IsActive && m.ChannelRoomType.ChannelPropertyMappingId == property.Id)
            .Select(m => m.RoomId).ToListAsync(ct)).ToHashSet();
        var orphans = activeRooms.Where(r => !mappedRoomIds.Contains(r.Id)).ToList();
        if (orphans.Count == 0)
        {
            if (titleChanged) await db.SaveChangesAsync(ct);
            return;
        }
        foreach (var room in orphans)
        {
            var baseCode = Cut(room.RoomCode, 100);
            var reusable = await db.ChannelRoomTypes.Include(t => t.Members)
                .SingleOrDefaultAsync(t => t.ChannelPropertyMappingId == property.Id && t.Code == baseCode, ct);
            if (reusable != null && !reusable.Members.Any(m => m.IsActive))
            {
                // A synced singleton may have been emptied while the room was being regrouped. Reuse it
                // so its remote room/rate UUIDs remain stable and no duplicate Code is inserted.
                reusable.IsActive = true;
                reusable.Members.Add(new ChannelRoomTypeMember { RoomId = room.Id, IsActive = true });
                continue;
            }

            db.ChannelRoomTypes.Add(new ChannelRoomType
            {
                ChannelPropertyMappingId = property.Id,
                Code = reusable == null ? baseCode : await UniqueRoomTypeCodeAsync(property.Id, baseCode, ct),
                Title = Cut(room.Name, 200),
                IsActive = true,
                Members = [new ChannelRoomTypeMember { RoomId = room.Id, IsActive = true }]
            });
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task<ChannexContentSyncResult> SyncContentAsync(CancellationToken ct)
    {
        var property = await PropertyAsync(ct);
        var connection = await ConnectionAsync(ct);
        var localProperty = connection.Properties.Single(p => p.ExternalPropertyId == property.Id);
        await EnsureRoomTypesAsync(localProperty, ct);
        var types = await db.ChannelRoomTypes
            .Include(t => t.Members).ThenInclude(m => m.Room).ThenInclude(r => r.RoomPricings)
            .Where(t => t.IsActive && t.ChannelPropertyMappingId == localProperty.Id)
            .OrderBy(t => t.Id).ToListAsync(ct);
        var inventory = await client.GetInventoryAsync(Options.Environment, Options.ApiKey, property, ct);
        // Channex rejects sell_mode changes with 422. Detect legacy bindings before *any* remote
        // content write; replacing a mapped plan needs a separate, channel-aware migration.
        foreach (var type in types)
        {
            var members = ActiveMembers(type);
            if (members.Count == 0) continue;
            ValidateHomogeneous(type, members);
            if (members[0].Capacity > 18)
                throw new ChannexStagingException($"{type.Title}: Channex per_person planı en çok 18 doluluk seçeneği kabul eder. Bu kapasite için ayrı per_room fiyat yolu gereklidir.");
            if (type.ExternalRatePlanId is { } planId
                && inventory.RatePlans.FirstOrDefault(p => p.Id == planId)?.SellMode == PerRoom)
                throw new ChannexStagingException($"{type.Title}: mevcut per_room fiyat planının sell_mode değeri değiştirilemez (Channex 422). Yeni per_person planı oluşturup OTA eşlemesini kontrollü taşıyın; eski plan aynı UUID ile dönüştürülmeyecek.");
            // Channex aynı property'de aynı başlıklı ikinci oda tipini 422 ile reddeder; yarım senkron bırakmamak için
            // oluşturulacak her tip hiçbir yazımdan önce denetlenir.
            if (type.ExternalRoomTypeId == null && !type.RoomTypeCreatePending)
                await EnsureRoomTitleFreeAsync(type, inventory, ct);
            // Kayıtlı uzak oda tipi silinmişse yazımdan önce durulur. Aynı başlıkta IVA'ya ait olmayan bir kayıt varsa
            // 'Yeniden oluştur' da 422 alacağından iki bilgi birlikte verilir (Yeniden oluştur'un çakışma metniyle).
            else if (type.ExternalRoomTypeId is { } storedRoomId && inventory.RoomTypes.All(r => r.Id != storedRoomId))
            {
                await EnsureRoomTitleFreeAsync(type, inventory, ct, $"{TypeLabel(type)}: kayıtlı Channex oda tipi silinmiş. ");
                throw new ChannexStagingException($"{TypeLabel(type)}: kayıtlı Channex oda tipi silinmiş. Oda Tipleri ekranından 'Yeniden oluştur' işlemini çalıştırın.");
            }
        }
        // An incomplete per_person plan is held after a failed read-back so repeated content syncs do not
        // resend options until an operator reviews the issue.
        var heldPlans = (await db.ChannelSyncIssues.AsNoTracking()
                .Where(i => i.ChannelConnectionId == connection.Id && i.IssueType == ObpConversionIssue && !i.IsResolved && i.ExternalReference != null)
                .Select(i => i.ExternalReference!).ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var writeShapes = new Dictionary<int, string?>();
        // Existing property is explicitly selected; never create a second hotel or activate an OTA channel.
        var title = await db.SiteSettings.Where(s => s.Key == "business_name").Select(s => s.Value).FirstOrDefaultAsync(ct);
        await client.SendAsync(Options.Environment, HttpMethod.Put, $"properties/{property.Id}", Options.ApiKey,
            new { property = new { title = string.IsNullOrWhiteSpace(title) ? property.Title : title, currency = "TRY" } }, ct);
        foreach (var type in types)
        {
            var members = ActiveMembers(type);
            if (members.Count == 0) continue;
            ValidateHomogeneous(type, members);
            var leader = members[0];
            var expectedRoomTitle = Cut(type.Title, 255);
            var attributes = new { property_id = property.Id, title = expectedRoomTitle, count_of_rooms = members.Count,
                occ_adults = leader.Capacity, occ_children = 0, occ_infants = 0, default_occupancy = Math.Min(leader.BaseGuestCount, leader.Capacity), room_kind = "room" };
            ChannexTestRoomType? remote;
            string roomTypeId;
            if (type.ExternalRoomTypeId == null)
            {
                roomTypeId = type.RoomTypeCreatePending
                    ? await ReconcilePendingRoomAsync(type, inventory, ct)
                    : await CreateRoomTypeAsync(type, inventory, property, attributes, expectedRoomTitle, members.Count, leader.Capacity, ct);
                remote = null;
            }
            else
            {
                roomTypeId = type.ExternalRoomTypeId;
                remote = inventory.RoomTypes.SingleOrDefault(r => r.Id == roomTypeId)
                    ?? throw new ChannexStagingException($"{TypeLabel(type)}: kayıtlı Channex oda tipi silinmiş. Oda Tipleri ekranından 'Yeniden oluştur' işlemini çalıştırın.");
            }
            if (remote != null && remote.RoomKind != "room")
                throw new ChannexStagingException("Channex oda tipi 'room' türünde değil; bu işlemle değiştirilemez.");
            if (remote != null)
            {
                var response = await client.SendAsync(Options.Environment, HttpMethod.Put, $"room_types/{remote.Id}", Options.ApiKey,
                    new { room_type = attributes }, ct);
                if (ResponseId(response) != remote.Id)
                    throw new ChannexStagingException("Channex oda tipi güncellemesi beklenmeyen bir kayıt döndürdü.");
            }
            var planTitle = type.RatePlanDisplayName == $"IVA STANDARD {type.Code} OBP"
                ? type.RatePlanDisplayName : $"IVA STANDARD {type.Code}";
            ChannexTestRatePlan? remotePlan;
            string ratePlanId;
            if (type.ExternalRatePlanId == null)
            {
                // A new plan is created directly in the per_person target shape (never a blind retry, see the saga).
                // A reconciled plan came from an earlier ambiguous create and is brought to the target below like any other.
                var reconciling = type.RatePlanCreatePending;
                ratePlanId = reconciling
                    ? await ReconcilePendingRatePlanAsync(type, inventory, roomTypeId, ct)
                    : await CreateRatePlanAsync(type, inventory, property, roomTypeId, planTitle, leader, ct);
                remotePlan = reconciling ? inventory.RatePlans.SingleOrDefault(r => r.Id == ratePlanId) : null;
            }
            else
            {
                ratePlanId = type.ExternalRatePlanId;
                remotePlan = inventory.RatePlans.SingleOrDefault(r => r.Id == ratePlanId)
                    ?? throw new ChannexStagingException($"{TypeLabel(type)}: kayıtlı fiyat planı silinmiş. Oda Tipleri ekranından 'Yeniden oluştur' işlemini çalıştırın.");
            }
            if (remotePlan != null && (remotePlan.RoomTypeId != roomTypeId || !IsIvaSellMode(remotePlan.SellMode) || remotePlan.RateMode != Manual))
                throw new ChannexStagingException("İçerik senkronizasyonu IVA'nın manuel standart fiyat planını (per_room veya per_person) gerektirir.");
            if (remotePlan != null)
            {
                // Only per_person plans reach this point. Channex does not allow changing sell_mode.
                // An open occupancy issue prevents repeated option writes until an operator reviews it.
                var hold = heldPlans.Contains(remotePlan.Id) && !IsTargetPlan(remotePlan, leader);
                var rateAttributes = PlanAttributes(property, roomTypeId, planTitle, PerPerson);
                if (!hold && !IsTargetPlan(remotePlan, leader))
                    rateAttributes["options"] = OptionPayload(leader, remotePlan.Options);
                var response = await client.SendAsync(Options.Environment, HttpMethod.Put, $"rate_plans/{remotePlan.Id}", Options.ApiKey,
                    new { rate_plan = rateAttributes }, ct);
                if (ResponseId(response) != remotePlan.Id)
                    throw new ChannexStagingException("Channex fiyat planı güncellemesi beklenmeyen bir kayıt döndürdü.");
                if (!hold && rateAttributes.ContainsKey("options"))
                    writeShapes[type.Id] = ResponseShape(response);
            }
            type.ExternalRoomTypeId = roomTypeId;
            type.ExternalRatePlanId = ratePlanId;
            type.RatePlanDisplayName = planTitle;
            await db.SaveChangesAsync(ct);
        }
        var readback = await client.GetInventoryAsync(Options.Environment, Options.ApiKey, await PropertyAsync(ct), ct);
        var notes = new List<string>();
        var errors = new List<string>();
        var refused = new List<(ChannelRoomType Type, Room Leader, ChannexTestRatePlan Plan)>();
        foreach (var type in types)
        {
            var members = ActiveMembers(type);
            if (members.Count == 0) continue;
            var leader = members[0];
            var remote = readback.RoomTypes.SingleOrDefault(r => r.Id == type.ExternalRoomTypeId);
            var plan = readback.RatePlans.SingleOrDefault(r => r.Id == type.ExternalRatePlanId);
            if (remote == null || remote.CountOfRooms != members.Count || remote.Adults != leader.Capacity || remote.Title != Cut(type.Title, 255)
                || plan == null || plan.RoomTypeId != remote.Id || plan.Title != type.RatePlanDisplayName)
                throw new ChannexStagingException("İçerik senkronizasyonu geri okuma kontrolünü geçemedi.");
            ClearRoomPending(type);
            ClearRatePending(type);
            // Options 1..Capacity and the primary adult count are proven by the read-back, never assumed from the request.
            if (IsTargetPlan(plan, leader))
            {
                await ResolveObpConversionIssueAsync(connection.Id, plan.Id, ct);
                continue;
            }
            if (heldPlans.Contains(plan.Id))
            {
                errors.Add($"{type.Title}: '{ObpConversionIssue}' uyarısı nedeniyle eksik kişi seçenekleri yeniden gönderilmedi " +
                    $"(geri okunan: {Shape(plan.SellMode, plan.Options)}). Fiyatlar bekletiliyor; uyarıyı inceledikten sonra çözün ve yeniden senkronize edin.");
                continue;
            }
            refused.Add((type, leader, plan));
        }
        foreach (var (type, leader, plan) in refused)
            errors.Add(await RecordIncompletePersonPlanAsync(connection.Id, type, leader, plan, writeShapes.GetValueOrDefault(type.Id), ct));
        // OTA'da satılan IVA planları (Standart dokunulmadan): eksik eşlemeler oluşturulur, ad/pansiyon tipi kurala göre yazılır.
        var soldPlans = await ReconcileSoldRatePlansAsync(connection, automatic: false, ct);
        errors.AddRange(soldPlans.Errors);
        notes.AddRange(soldPlans.Notes);
        var state = await StateAsync(connection.Id, ct);
        state.PlannedInventoryJson = "[]";
        state.LastFullPushAt = null;
        await db.SaveChangesAsync(ct);
        // An incomplete occupancy structure is still reported as a failure of this sync.
        if (errors.Count > 0) throw new ChannexStagingException(string.Join(" ", errors));
        return new ChannexContentSyncResult(notes);
    }

    /// <summary>
    /// Standart rate plan'a pansiyon tipini (<c>meal_type</c>) yazar (docs/RATE_PLAN_BOARD_TYPES.md karar 9). Yalnız operatör
    /// düğmesiyle çağrılır, hiçbir senkron döngüsü bunu yapmaz. Bağlı OTA kanalı varken reddedilir (OTA öğün eşlemesi
    /// değişebilir); yazımdan önce ve sonra kanal sayısı ve geri okuma denetlenir. İçerik senkronu bu alanı göndermez.
    /// </summary>
    public async Task<string> SetStandardMealTypeAsync(int propertyMappingId, int roomTypeId, CancellationToken ct)
    {
        var type = await db.ChannelRoomTypes.Include(t => t.Members).ThenInclude(m => m.Room)
            .Include(t => t.ChannelPropertyMapping).ThenInclude(p => p.ChannelConnection)
            .SingleOrDefaultAsync(t => t.Id == roomTypeId && t.IsActive && t.ChannelPropertyMappingId == propertyMappingId
                && t.ChannelPropertyMapping.ChannelConnection.ProviderCode == ChannexStagingMappingService.ProviderCode, ct)
            ?? throw new ChannexStagingException("Oda tipi bu tenant/property kapsamında bulunamadı.");
        var property = await PropertyAsync(ct);
        if (!string.Equals(type.ChannelPropertyMapping.ExternalPropertyId, property.Id, StringComparison.OrdinalIgnoreCase))
            throw new ChannexStagingException("Oda tipi yapılandırılmış Channex property ile uyuşmuyor.");
        var members = ActiveMembers(type);
        if (members.Count == 0) throw new ChannexStagingException("Pansiyon tipi için aktif oda gereklidir.");
        if (type.RoomTypeCreatePending || type.RatePlanCreatePending || string.IsNullOrWhiteSpace(type.ExternalRoomTypeId)
            || string.IsNullOrWhiteSpace(type.ExternalRatePlanId))
            throw new ChannexStagingException("Önce oda tipi ve standart fiyat planı eşlemesini doğrulayın.");
        var mealType = StandardMealType(members);
        if (await client.GetConnectedChannelCountAsync(Options.Environment, Options.ApiKey, property, ct) != 0)
            throw new ChannexStagingException("Property üzerinde bağlı OTA kanalı var; pansiyon tipi otomatik yazılmaz. Kanal öğün eşlemesini önce kontrollü hazırlayın.");
        var inventory = await client.GetInventoryAsync(Options.Environment, Options.ApiKey, property, ct);
        var plan = inventory.RatePlans.SingleOrDefault(p => p.Id == type.ExternalRatePlanId);
        if (plan == null || plan.RoomTypeId != type.ExternalRoomTypeId || plan.RateMode != Manual || !IsIvaSellMode(plan.SellMode))
            throw new ChannexStagingException("Standart fiyat planı Channex'te beklenen yapıda değil; pansiyon tipi yazılmadı.");
        if (plan.MealType == mealType)
            return $"Standart planın pansiyon tipi zaten '{mealType}'; değişiklik gönderilmedi.";
        var attributes = PlanAttributes(property, plan.RoomTypeId, plan.Title, plan.SellMode);
        attributes["meal_type"] = mealType;
        var response = await client.SendAsync(Options.Environment, HttpMethod.Put, $"rate_plans/{plan.Id}", Options.ApiKey,
            new { rate_plan = attributes }, ct);
        if (ResponseId(response) != plan.Id)
            throw new ChannexStagingException("Channex fiyat planı güncellemesi beklenmeyen bir kayıt döndürdü.");
        var readback = await client.GetInventoryAsync(Options.Environment, Options.ApiKey, property, ct);
        var after = readback.RatePlans.SingleOrDefault(p => p.Id == plan.Id);
        if (after == null || after.MealType != mealType || after.SellMode != plan.SellMode
            || (after.Options ?? []).Count != (plan.Options ?? []).Count)
            throw new ChannexStagingException("Pansiyon tipi geri okumada doğrulanamadı; planı Channex'te kontrol edin.");
        if (await client.GetConnectedChannelCountAsync(Options.Environment, Options.ApiKey, property, ct) != 0)
            throw new ChannexStagingException("Yazım sırasında OTA kanalı bağlandı; kanal öğün eşlemesini kontrol edin.");
        return $"Standart planın pansiyon tipi '{mealType}' olarak yazıldı ve geri okumayla doğrulandı.";
    }

    // Standart fiyatın pansiyon tipi odanın kahvaltı kutusundan; tipteki odalar farklıysa belirsizdir ve "none" gider.
    public static string StandardMealType(IReadOnlyList<Room> members) =>
        members.All(r => r.PriceIncludesBreakfast) ? BoardTypes.ChannexMealType(BoardType.BedAndBreakfast)
        : members.All(r => !r.PriceIncludesBreakfast) ? BoardTypes.ChannexMealType(BoardType.RoomOnly)
        : "none";

    /// <summary>Move a legacy binding only while the property has no connected OTA channels.
    /// The old plan remains intact and the new plan is read back before IVA changes its binding.</summary>
    public async Task<string> MigrateLegacyRatePlanAsync(int propertyMappingId, int roomTypeId, CancellationToken ct)
    {
        var type = await db.ChannelRoomTypes.Include(t => t.Members).ThenInclude(m => m.Room).ThenInclude(r => r.RoomPricings)
            .Include(t => t.ChannelPropertyMapping).ThenInclude(p => p.ChannelConnection)
            .SingleOrDefaultAsync(t => t.Id == roomTypeId && t.IsActive && t.ChannelPropertyMappingId == propertyMappingId
                && t.ChannelPropertyMapping.ChannelConnection.ProviderCode == ChannexStagingMappingService.ProviderCode, ct)
            ?? throw new ChannexStagingException("Oda tipi bu tenant/property kapsamında bulunamadı.");
        var property = await PropertyAsync(ct);
        if (!string.Equals(type.ChannelPropertyMapping.ExternalPropertyId, property.Id, StringComparison.OrdinalIgnoreCase))
            throw new ChannexStagingException("Oda tipi yapılandırılmış Channex property ile uyuşmuyor.");
        var members = ActiveMembers(type);
        if (members.Count == 0) throw new ChannexStagingException("Geçiş için aktif oda gereklidir.");
        ValidateHomogeneous(type, members);
        var leader = members[0];
        if (leader.Capacity > 18)
            throw new ChannexStagingException("Channex per_person planı en çok 18 doluluk seçeneği kabul eder.");
        if (type.RoomTypeCreatePending || string.IsNullOrWhiteSpace(type.ExternalRoomTypeId)
            || string.IsNullOrWhiteSpace(type.ExternalRatePlanId))
            throw new ChannexStagingException("Önce oda tipi ve eski fiyat planı eşlemesini doğrulayın.");
        var inventory = await client.GetInventoryAsync(Options.Environment, Options.ApiKey, property, ct);
        var room = inventory.RoomTypes.SingleOrDefault(r => r.Id == type.ExternalRoomTypeId);
        var oldPlan = inventory.RatePlans.SingleOrDefault(r => r.Id == type.ExternalRatePlanId);
        if (room == null || room.RoomKind != "room" || room.CountOfRooms != members.Count || room.Adults != leader.Capacity
            || oldPlan == null || oldPlan.RoomTypeId != room.Id || oldPlan.SellMode != PerRoom
            || oldPlan.RateMode != Manual || oldPlan.Currency != "TRY")
            throw new ChannexStagingException("Eski per_room planı ve oda tipi beklenen yapıda değil; geçiş durduruldu.");
        if (await client.GetConnectedChannelCountAsync(Options.Environment, Options.ApiKey, property, ct) != 0)
            throw new ChannexStagingException("Property üzerinde bağlı OTA kanalı var. Önce kanal fiyat planı eşlemeleri için kontrollü geçiş hazırlayın.");
        var title = Cut($"IVA STANDARD {type.Code} OBP", 200);
        ChannexTestRatePlan? replacement;
        if (type.RatePlanCreatePending)
        {
            var candidates = (await OwnedRateCandidatesAsync(type, inventory, ct)).Where(p => p.RoomTypeId == room.Id).ToList();
            if (candidates.Count != 1 || candidates[0].Title != title)
                throw new ChannexStagingException("Yeni fiyat planının önceki oluşturma sonucu kesin uzlaştırılamadı; yeni POST gönderilmedi.");
            replacement = candidates[0];
            if (replacement.SellMode == PerPerson && replacement.Currency == "TRY"
                && replacement.RateMode == Manual && !IsTargetPlan(replacement, leader))
            {
                var attributes = PlanAttributes(property, room.Id, title, PerPerson);
                attributes["options"] = OptionPayload(leader, replacement.Options);
                var response = await client.SendAsync(Options.Environment, HttpMethod.Put,
                    $"rate_plans/{replacement.Id}", Options.ApiKey, new { rate_plan = attributes }, ct);
                if (ResponseId(response) != replacement.Id)
                    throw new ChannexStagingException("Channex fiyat planı seçenek güncellemesi beklenmeyen kayıt döndürdü.");
                var repaired = await client.GetInventoryAsync(Options.Environment, Options.ApiKey, property, ct);
                replacement = repaired.RatePlans.SingleOrDefault(p => p.Id == replacement.Id);
            }
        }
        else
        {
            if (inventory.RatePlans.Any(p => p.Title == title))
                throw new ChannexStagingException("Yeni fiyat planı adı Channex'te zaten var; otomatik sahiplenme yapılmadı.");
            var id = await CreateRatePlanAsync(type, inventory, property, room.Id, title, leader, ct, preserveBinding: true);
            var readback = await client.GetInventoryAsync(Options.Environment, Options.ApiKey, property, ct);
            replacement = readback.RatePlans.SingleOrDefault(p => p.Id == id);
        }
        if (replacement == null || replacement.RoomTypeId != room.Id || replacement.Title != title
            || replacement.Currency != "TRY" || !IsTargetPlan(replacement, leader))
            throw new ChannexStagingException("Yeni per_person planı ve doluluk seçenekleri geri okumada doğrulanamadı; eski eşleme korundu.");
        if (await client.GetConnectedChannelCountAsync(Options.Environment, Options.ApiKey, property, ct) != 0)
            throw new ChannexStagingException("Geçiş sırasında OTA kanalı bağlandı; eski eşleme korundu.");
        var oldId = type.ExternalRatePlanId;
        type.ExternalRatePlanId = replacement.Id;
        type.RatePlanDisplayName = title;
        ClearRatePending(type);
        await SupersedeStaleJobsAsync(type.ChannelPropertyMapping.ChannelConnectionId, new[] { oldId }, ct);
        var state = await StateAsync(type.ChannelPropertyMapping.ChannelConnectionId, ct);
        state.PlannedInventoryJson = "[]";
        state.LastFullPushAt = null;
        await db.SaveChangesAsync(ct);
        return "Yeni kişi başı plan doğrulandı ve IVA eşlemesi taşındı. Eski plan Channex'te korundu; şimdi tam fiyat/stok gönderimini ve geri okumayı çalıştırın.";
    }

    /// <summary>Reads the complete remote inventory once. Transport/API failures propagate and are
    /// never interpreted as deleted content.</summary>
    public async Task<IReadOnlyDictionary<int, ChannexContentState>> InspectContentAsync(
        int propertyMappingId, CancellationToken ct)
    {
        var mapping = await db.ChannelPropertyMappings.AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == propertyMappingId
                && p.ChannelConnection.ProviderCode == ChannexStagingMappingService.ProviderCode, ct)
            ?? throw new ChannexStagingException("Channex property eşleştirmesi bulunamadı.");
        var property = await PropertyAsync(ct);
        if (!string.Equals(mapping.ExternalPropertyId, property.Id, StringComparison.OrdinalIgnoreCase))
            throw new ChannexStagingException("Channex property eşleştirmesi tenant bağlantısıyla uyuşmuyor.");
        var inventory = await client.GetInventoryAsync(Options.Environment, Options.ApiKey, property, ct);
        var types = await db.ChannelRoomTypes.AsNoTracking()
            .Where(t => t.IsActive && t.ChannelPropertyMappingId == propertyMappingId).ToListAsync(ct);
        return types.ToDictionary(t => t.Id, t => ContentState(t, inventory));
    }

    /// <summary>Repairs only a remotely deleted IVA room type/rate plan. Caller owns the tenant
    /// Channex advisory lock and transaction.</summary>
    public async Task<ChannexContentRepairResult> RepairContentAsync(
        int propertyMappingId, int roomTypeId, CancellationToken ct)
    {
        var type = await db.ChannelRoomTypes.Include(t => t.Members).ThenInclude(m => m.Room).ThenInclude(r => r.RoomPricings)
            .Include(t => t.ChannelPropertyMapping).ThenInclude(p => p.ChannelConnection)
            .SingleOrDefaultAsync(t => t.Id == roomTypeId && t.IsActive
                && t.ChannelPropertyMappingId == propertyMappingId
                && t.ChannelPropertyMapping.ChannelConnection.ProviderCode == ChannexStagingMappingService.ProviderCode, ct)
            ?? throw new ChannexStagingException("Oda tipi bu tenant/property kapsamında bulunamadı.");
        var property = await PropertyAsync(ct);
        if (!string.Equals(type.ChannelPropertyMapping.ExternalPropertyId, property.Id, StringComparison.OrdinalIgnoreCase))
            throw new ChannexStagingException("Oda tipi yapılandırılmış Channex property ile uyuşmuyor.");

        // This fresh read is authoritative. Any API/transport error aborts before local IDs change.
        var inventory = await client.GetInventoryAsync(Options.Environment, Options.ApiKey, property, ct);
        var state = ContentState(type, inventory);
        if (IsLegacyMigrationPending(type))
            throw new ChannexStagingException("Kişi başı fiyat planı geçişi bekliyor; genel onarım yerine 'Eski fiyat planını kişi başına geçir' işlemini yeniden çalıştırın.");
        if (state == ChannexContentState.Healthy)
            return new(state, type.ExternalRoomTypeId!, type.ExternalRatePlanId!, false);
        if (state is ChannexContentState.New or ChannexContentState.Mismatch)
            throw new ChannexStagingException(state == ChannexContentState.New
                ? "Bu oda tipi henüz senkronize edilmemiş; normal içerik senkronizasyonunu kullanın."
                : "Uzak oda/fiyat planı mevcut ancak IVA yapısıyla uyuşmuyor; otomatik onarım güvenli değil.");

        var members = ActiveMembers(type);
        if (members.Count == 0)
            throw new ChannexStagingException("Uzak kaydı yeniden oluşturmak için oda tipinde en az bir aktif oda olmalıdır.");
        NormalizeLegacyAutomaticTitle(type, members);
        ValidateHomogeneous(type, members);
        if (members[0].Capacity > 18)
            throw new ChannexStagingException($"{type.Title}: Channex per_person planı en çok 18 doluluk seçeneği kabul eder. Bu kapasite için ayrı per_room fiyat yolu gereklidir.");
        var leader = members[0];
        var oldRoomId = type.ExternalRoomTypeId;
        var oldRateId = type.ExternalRatePlanId;
        var expectedRoomTitle = Cut(type.Title, 255);
        var expectedPlanTitle = $"IVA STANDARD {type.Code}";
        var roomAttributes = new
        {
            property_id = property.Id, title = expectedRoomTitle, count_of_rooms = members.Count,
            occ_adults = leader.Capacity, occ_children = 0, occ_infants = 0,
            default_occupancy = Math.Min(leader.BaseGuestCount, leader.Capacity), room_kind = "room"
        };

        string remoteRoomId;
        var staleSoldPlans = new List<string>();
        var mappedRoom = type.ExternalRoomTypeId == null ? null
            : inventory.RoomTypes.SingleOrDefault(r => r.Id == type.ExternalRoomTypeId);
        if (mappedRoom == null)
        {
            if (!type.RoomTypeCreatePending) await EnsureRoomTitleFreeAsync(type, inventory, ct);
            remoteRoomId = type.RoomTypeCreatePending
                ? await ReconcilePendingRoomAsync(type, inventory, ct)
                : await CreateRoomTypeAsync(type, inventory, property, roomAttributes, expectedRoomTitle, members.Count, leader.Capacity, ct);
            type.ExternalRoomTypeId = remoteRoomId;
            type.ExternalRatePlanId = null;
            ClearRatePending(type);
            type.RatePlanDisplayName = null;
            // Silinen oda tipinin satılan planları da gitmiştir; eşlemeler boşaltılır ve sonraki senkronda yeniden oluşturulur.
            staleSoldPlans.AddRange(await ResetSoldPlansAsync(type.Id, ct));
            inventory = await client.GetInventoryAsync(Options.Environment, Options.ApiKey, property, ct);
        }
        else
        {
            remoteRoomId = mappedRoom.Id; // Healthy mapped room type is deliberately left untouched.
            if (mappedRoom.CountOfRooms != members.Count || mappedRoom.Adults != leader.Capacity || mappedRoom.RoomKind != "room")
                throw new ChannexStagingException("Sağlam uzak oda tipi IVA kapasitesiyle uyuşmuyor; fiyat planı onarımı durduruldu.");
            var response = await client.SendAsync(Options.Environment, HttpMethod.Put, $"room_types/{remoteRoomId}", Options.ApiKey,
                new { room_type = roomAttributes }, ct);
            if (ResponseId(response) != remoteRoomId)
                throw new ChannexStagingException("Channex oda tipi güncellemesi beklenmeyen bir kayıt döndürdü.");
        }

        string remoteRateId;
        var createdPlan = false;
        var mappedPlan = type.ExternalRatePlanId == null ? null
            : inventory.RatePlans.SingleOrDefault(r => r.Id == type.ExternalRatePlanId && r.RoomTypeId == remoteRoomId);
        if (mappedPlan != null)
            remoteRateId = mappedPlan.Id;
        else if (type.RatePlanCreatePending)
            remoteRateId = await ReconcilePendingRatePlanAsync(type, inventory, remoteRoomId, ct);
        else
        {
            remoteRateId = await CreateRatePlanAsync(type, inventory, property, remoteRoomId,
                expectedPlanTitle, leader, ct);
            createdPlan = true;
        }
        type.ExternalRatePlanId = remoteRateId;
        type.RatePlanDisplayName = expectedPlanTitle;
        await db.SaveChangesAsync(ct);

        var readback = await client.GetInventoryAsync(Options.Environment, Options.ApiKey, property, ct);
        var room = readback.RoomTypes.SingleOrDefault(r => r.Id == remoteRoomId);
        var plan = readback.RatePlans.SingleOrDefault(r => r.Id == remoteRateId);
        // A healthy or reconciled plan may still be a legacy per_room plan; content sync rejects it before writes.
        if (room == null || room.Title != expectedRoomTitle || room.CountOfRooms != members.Count
            || room.Adults != leader.Capacity || room.RoomKind != "room"
            || plan == null || plan.RoomTypeId != remoteRoomId || plan.Title != expectedPlanTitle
            || plan.RateMode != Manual || plan.Currency != "TRY" || !IsIvaSellMode(plan.SellMode))
            throw new ChannexStagingException("Onarılan Channex oda tipi/fiyat planı geri okuma kontrolünü geçemedi.");
        ClearRoomPending(type);
        ClearRatePending(type);
        // A plan created by this call was sent in the per_person target shape. If Channex did not keep its occupancy
        // options, retain its immutable sell mode and hold prices until the operator reviews the issue.
        string? occupancyNote = null;
        if (createdPlan && !IsTargetPlan(plan, leader))
            occupancyNote = await RecordIncompletePersonPlanAsync(type.ChannelPropertyMapping.ChannelConnectionId, type, leader, plan, null, ct);

        await SupersedeStaleJobsAsync(type.ChannelPropertyMapping.ChannelConnectionId, staleSoldPlans.Append(oldRoomId).Append(oldRateId), ct);
        await db.SaveChangesAsync(ct);
        try { await PlanAsync(type.ChannelPropertyMapping.ChannelConnection, true, ct); }
        catch (ChannexStagingException ex) when (!ex.IsLockBusy)
        {
            // Bu tipin onarımı kalıcı; tam gönderimi başka bir tip durdurdu. İkisi birlikte söylenir.
            throw new ChannexStagingException($"{TypeLabel(type)} Channex'te yeniden oluşturuldu ve geri okuma doğrulandı; " +
                $"tam fiyat/stok gönderimi ise kuyruğa alınamadı: {ex.Message}", code: ex.Code);
        }
        return new(state, remoteRoomId, remoteRateId, true, occupancyNote);
    }

    /// <summary>Per pending type: which part still needs a controlled manual binding, and the ownership-safe
    /// candidates (baseline-new, signature-matching, unclaimed). A part needs binding while its create is pending
    /// and its stored remote id is empty OR no longer exists remotely (e.g. an old id deleted in Channex).
    /// Rows without durable evidence get no candidates.</summary>
    public async Task<IReadOnlyDictionary<int, ChannexPendingBinding>> PendingBindingsAsync(int propertyMappingId, CancellationToken ct)
    {
        var mapping = await db.ChannelPropertyMappings.AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == propertyMappingId
                && p.ChannelConnection.ProviderCode == ChannexStagingMappingService.ProviderCode, ct)
            ?? throw new ChannexStagingException("Channex property eşleştirmesi bulunamadı.");
        var property = await PropertyAsync(ct);
        if (!string.Equals(mapping.ExternalPropertyId, property.Id, StringComparison.OrdinalIgnoreCase))
            throw new ChannexStagingException("Channex property eşleştirmesi tenant bağlantısıyla uyuşmuyor.");
        var inventory = await client.GetInventoryAsync(Options.Environment, Options.ApiKey, property, ct);
        var types = await db.ChannelRoomTypes.AsNoTracking()
            .Where(t => t.IsActive && t.ChannelPropertyMappingId == propertyMappingId
                && (t.RoomTypeCreatePending || t.RatePlanCreatePending)).ToListAsync(ct);
        var result = new Dictionary<int, ChannexPendingBinding>();
        foreach (var type in types)
        {
            var (needsRoom, needsRate) = BindingNeeds(type, inventory);
            var list = new List<ChannexRemoteCandidate>();
            if (needsRoom)
                foreach (var r in await OwnedRoomCandidatesAsync(type, inventory, ct))
                    list.Add(new(r.Id, "room", $"{r.Title} · {r.CountOfRooms} oda · {r.Adults} yetişkin"));
            if (needsRate)
                foreach (var r in await OwnedRateCandidatesAsync(type, inventory, ct))
                    list.Add(new(r.Id, "rate", $"{r.Title} · manuel {r.SellMode} {r.Currency}"));
            result[type.Id] = new(needsRoom, needsRate, list);
        }
        return result;
    }

    /// <summary>Ownership-safe candidates per pending type (see <see cref="PendingBindingsAsync"/>).</summary>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<ChannexRemoteCandidate>>> PendingCandidatesAsync(
        int propertyMappingId, CancellationToken ct) =>
        (await PendingBindingsAsync(propertyMappingId, ct)).ToDictionary(p => p.Key, p => p.Value.Candidates);

    /// <summary>Controlled manual resolution: an authorized user explicitly binds a reviewed remote record to a pending
    /// type. The decision uses the live remote inventory: a part is bound when its create is pending and its stored id
    /// is empty or no longer exists remotely. The supplied id must exist for this property, be unclaimed by another
    /// local type and match the IVA structure; a blind or foreign id is rejected. Replaced old ids stay recorded in a
    /// resolved audit issue and their queued jobs are superseded. If the room was re-bound but its (non-pending) rate
    /// plan died with the old room, the result asks for "Yeniden oluştur". Caller owns the tenant advisory lock.</summary>
    public async Task<ChannexBindResult> BindPendingRemoteAsync(int propertyMappingId, int roomTypeId,
        string? remoteRoomTypeId, string? remoteRatePlanId, CancellationToken ct)
    {
        var type = await db.ChannelRoomTypes.Include(t => t.Members).ThenInclude(m => m.Room).ThenInclude(r => r.RoomPricings)
            .Include(t => t.ChannelPropertyMapping).ThenInclude(p => p.ChannelConnection)
            .SingleOrDefaultAsync(t => t.Id == roomTypeId && t.IsActive && t.ChannelPropertyMappingId == propertyMappingId
                && t.ChannelPropertyMapping.ChannelConnection.ProviderCode == ChannexStagingMappingService.ProviderCode, ct)
            ?? throw new ChannexStagingException("Oda tipi bu tenant/property kapsamında bulunamadı.");
        if (!type.RoomTypeCreatePending && !type.RatePlanCreatePending)
            throw new ChannexStagingException("Bu oda tipinde bekleyen (belirsiz) bir oluşturma işlemi yok.");
        if (IsLegacyMigrationPending(type))
            throw new ChannexStagingException("Kişi başı fiyat planı geçişi bekliyor; elle eşleştirme yerine geçiş işlemini yeniden çalıştırın.");
        var property = await PropertyAsync(ct);
        if (!string.Equals(type.ChannelPropertyMapping.ExternalPropertyId, property.Id, StringComparison.OrdinalIgnoreCase))
            throw new ChannexStagingException("Oda tipi yapılandırılmış Channex property ile uyuşmuyor.");
        var members = ActiveMembers(type);
        if (members.Count == 0) throw new ChannexStagingException("Eşleştirme için oda tipinde en az bir aktif oda olmalıdır.");
        ValidateHomogeneous(type, members);
        var leader = members[0];
        var inventory = await client.GetInventoryAsync(Options.Environment, Options.ApiKey, property, ct);
        var (needsRoom, _) = BindingNeeds(type, inventory);
        var replaced = new List<string>();

        if (needsRoom)
        {
            if (string.IsNullOrWhiteSpace(remoteRoomTypeId) || !Guid.TryParse(remoteRoomTypeId, out var rid))
                throw new ChannexStagingException("Geçerli bir uzak oda tipi kimliği (UUID) girin.");
            var id = rid.ToString("D");
            if ((await OtherClaimedRoomIdsAsync(type, ct)).Contains(id))
                throw new ChannexStagingException("Bu uzak oda tipi başka bir yerel tipe bağlı; eşleştirilemez.");
            var room = inventory.RoomTypes.SingleOrDefault(r => r.Id == id)
                ?? throw new ChannexStagingException("Uzak oda tipi bu property'de bulunamadı.");
            if (room.RoomKind != "room" || room.CountOfRooms != members.Count || room.Adults != leader.Capacity)
                throw new ChannexStagingException("Seçilen uzak oda tipi IVA yapısıyla uyuşmuyor (tür/oda sayısı/kapasite).");
            if (!string.IsNullOrWhiteSpace(type.ExternalRoomTypeId)) replaced.Add(type.ExternalRoomTypeId);
            type.ExternalRoomTypeId = id;
            // Eski oda tipine bağlı satılan planlar onunla birlikte geçersizdir; sonraki senkronda yeni oda tipinde oluşturulur.
            replaced.AddRange(await ResetSoldPlansAsync(type.Id, ct));
        }
        if (type.RoomTypeCreatePending)
            ClearRoomPending(type); // bound above, or the stored id already exists remotely (verified by readback below)
        var boundRoomId = type.ExternalRoomTypeId ?? throw new ChannexStagingException("Önce oda tipini eşleştirin.");

        // A plan belongs to one room type: evaluate it against the (possibly new) room.
        var rateMapped = HasValidRateMapping(type, inventory, boundRoomId);
        if (type.RatePlanCreatePending && !rateMapped)
        {
            if (string.IsNullOrWhiteSpace(remoteRatePlanId) || !Guid.TryParse(remoteRatePlanId, out var pid))
                throw new ChannexStagingException("Geçerli bir uzak fiyat planı kimliği (UUID) girin.");
            var id = pid.ToString("D");
            if ((await OtherClaimedRateIdsAsync(type, ct)).Contains(id))
                throw new ChannexStagingException("Bu uzak fiyat planı başka bir yerel tipe bağlı; eşleştirilemez.");
            var plan = inventory.RatePlans.SingleOrDefault(r => r.Id == id)
                ?? throw new ChannexStagingException("Uzak fiyat planı bu property'de bulunamadı.");
            if (plan.RoomTypeId != boundRoomId || !IsIvaSellMode(plan.SellMode) || plan.RateMode != Manual
                || (!string.IsNullOrEmpty(plan.Currency) && plan.Currency != "TRY"))
                throw new ChannexStagingException("Seçilen fiyat planı bu oda tipine ait manuel (per_room/per_person) TRY planı değil.");
            if (!string.IsNullOrWhiteSpace(type.ExternalRatePlanId)) replaced.Add(type.ExternalRatePlanId);
            type.ExternalRatePlanId = id;
            type.RatePlanDisplayName = $"IVA STANDARD {type.Code}";
            rateMapped = true;
        }
        if (type.RatePlanCreatePending)
            ClearRatePending(type); // bound above, or already backed by a live plan of the bound room
        await db.SaveChangesAsync(ct);

        var readback = await client.GetInventoryAsync(Options.Environment, Options.ApiKey, property, ct);
        var boundRoom = readback.RoomTypes.SingleOrDefault(r => r.Id == type.ExternalRoomTypeId);
        var boundPlan = rateMapped ? readback.RatePlans.SingleOrDefault(r => r.Id == type.ExternalRatePlanId) : null;
        if (boundRoom == null || boundRoom.RoomKind != "room" || boundRoom.CountOfRooms != members.Count || boundRoom.Adults != leader.Capacity
            || rateMapped && (boundPlan == null || boundPlan.RoomTypeId != type.ExternalRoomTypeId
                || !IsIvaSellMode(boundPlan.SellMode) || boundPlan.RateMode != Manual))
            throw new ChannexStagingException("Elle eşleştirilen kayıt geri okuma kontrolünü geçemedi.");

        if (replaced.Count > 0)
        {
            var connectionId = type.ChannelPropertyMapping.ChannelConnectionId;
            await SupersedeStaleJobsAsync(connectionId, replaced, ct);
            // Audit trail: the replaced (remotely deleted) ids stay recorded; resolved so it never blocks Doctor.
            db.ChannelSyncIssues.Add(new ChannelSyncIssue
            {
                ChannelConnectionId = connectionId, IssueType = "manual_binding", Severity = ChannelSyncIssueSeverity.Information,
                ExternalReference = Cut(string.Join(",", replaced), 200), IsResolved = true, ResolvedAt = DateTime.UtcNow,
                Message = Cut($"{type.Title} ({type.Code}): belirsiz oluşturma elle eşleştirildi. Eski uzak kimlik(ler): {string.Join(", ", replaced)}; "
                    + $"yeni oda tipi {type.ExternalRoomTypeId}, fiyat planı {(rateMapped ? type.ExternalRatePlanId : "eksik (Yeniden oluştur gerekli)")}.", 2000)
            });
            await db.SaveChangesAsync(ct);
        }
        if (!rateMapped)
            return new ChannexBindResult(RatePlanRepairRequired: true);
        await PlanAsync(type.ChannelPropertyMapping.ChannelConnection, true, ct);
        return new ChannexBindResult(RatePlanRepairRequired: false);
    }

    // A part needs manual binding while its create is pending and no live remote record backs its stored id.
    // A pending plan can only be valid on a live room, so a room that must be re-bound also invalidates the plan.
    private static (bool Room, bool Rate) BindingNeeds(ChannelRoomType type, ChannexInventory inventory)
    {
        var roomMapped = HasValidRoomMapping(type, inventory);
        return (type.RoomTypeCreatePending && !roomMapped,
            type.RatePlanCreatePending && !HasValidRateMapping(type, inventory, roomMapped ? type.ExternalRoomTypeId : null));
    }

    private static bool HasValidRoomMapping(ChannelRoomType type, ChannexInventory inventory) =>
        !string.IsNullOrWhiteSpace(type.ExternalRoomTypeId) && inventory.RoomTypes.Any(r => r.Id == type.ExternalRoomTypeId);

    private static bool HasValidRateMapping(ChannelRoomType type, ChannexInventory inventory, string? roomTypeId) =>
        !string.IsNullOrWhiteSpace(type.ExternalRatePlanId) && roomTypeId != null
        && inventory.RatePlans.Any(r => r.Id == type.ExternalRatePlanId && r.RoomTypeId == roomTypeId);

    public async Task<List<ChannexDay>> SnapshotAsync(ChannelConnection connection, CancellationToken ct)
    {
        var snapshot = await BuildSnapshotAsync(connection, ct);
        var held = (await OpenSaleHoldsAsync(connection.Id, ct)).Select(h => h.ExternalReference!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ApplySaleHolds(snapshot.Days, held);
    }

    // Unmapped types and unassigned rooms are not sold through Channex; they are reported, never allowed to stop the
    // stock of the mapped types (one forgotten type must not freeze every OTA availability update).
    /// <summary><paramref name="PrimaryOccupancies"/>: Channex'teki per_person planın ana (is_primary) kişi sayısı, plan
    /// kimliğine göre (geri okunan plan seçeneklerinden; tek ana seçeneği olmayan plan listede yoktur).</summary>
    private sealed record ChannexSnapshot(List<ChannexDay> Days, List<string> WithheldRatePlanIds,
        List<string> UnmappedTypes, List<string> UnassignedRooms, List<string>? SoldPlanProblems = null,
        IReadOnlyDictionary<string, int>? PrimaryOccupancies = null)
    {
        public int? PrimaryOccupancy(ChannexDay day) =>
            PrimaryOccupancies != null && PrimaryOccupancies.TryGetValue(day.RatePlanId, out var occupancy) ? occupancy : null;
    }

    // Channex bir per_person planın günlük fiyatını okumada tek skaler `rate` olarak döndürür; bu, planın ana (is_primary)
    // seçeneğinin fiyatıdır. Ana seçenek plan okumasından (ChannexStagingClient.ReadRateOptions) alınır.
    private static Dictionary<string, int> PrimaryOccupancies(ChannexInventory remote) =>
        remote.RatePlans.Where(p => p.SellMode == PerPerson)
            .Select(p => (p.Id, Primary: (p.Options ?? []).Where(o => o.IsPrimary).Select(o => o.Occupancy).Distinct().ToList()))
            .Where(p => p.Primary.Count == 1)
            .GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Primary[0], StringComparer.OrdinalIgnoreCase);

    public const string UnmappedTypeIssue = "unmapped_room_type";
    public const string UnassignedRoomIssue = "unassigned_room";

    private async Task<ChannexSnapshot> BuildSnapshotAsync(ChannelConnection connection, CancellationToken ct)
    {
        var property = await PropertyAsync(ct);
        var remote = await client.GetInventoryAsync(Options.Environment, Options.ApiKey, property, ct);
        var types = await db.ChannelRoomTypes
            .Include(t => t.Members).ThenInclude(m => m.Room).ThenInclude(r => r.RoomPricings)
            .Where(t => t.IsActive && t.ChannelPropertyMapping.ChannelConnectionId == connection.Id && t.ChannelPropertyMapping.ExternalPropertyId == property.Id)
            .ToListAsync(ct);
        var activeRooms = await db.Rooms.Where(r => r.IsActive).Select(r => new { r.Id, r.RoomCode }).ToListAsync(ct);
        var mappedRoomIds = types.SelectMany(t => t.Members.Where(m => m.IsActive).Select(m => m.RoomId)).ToHashSet();
        if (types.Count == 0)
            throw new ChannexStagingException("Hiçbir oda tipi tanımlı değil. Önce içerik senkronizasyonu veya eşleştirme yapın.",
                code: ChannexStagingException.SetupIncompleteCode);
        var structureProblems = new List<string>();
        var unassigned = activeRooms.Where(r => !mappedRoomIds.Contains(r.Id)).Select(r => r.RoomCode).Order(StringComparer.Ordinal).ToList();
        var unmapped = new List<string>();
        var start = Options.Today.ToDateTime(TimeOnly.MinValue);
        var end = start.AddDays(Options.HorizonDays);
        var reservations = await db.Reservations.AsNoTracking().Where(r => r.CheckInDate < end && r.CheckOutDate > start && r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow).ToListAsync(ct);
        var blocks = await db.BlockedDates.AsNoTracking().Where(b => b.StartDate < end && b.EndDate > start).ToListAsync(ct);
        var rules = await db.ChannelStayRestrictions.AsNoTracking()
            .Where(r => r.ChannelRoomType.ChannelPropertyMapping.ChannelConnectionId == connection.Id
                && r.ChannelRoomType.ChannelPropertyMapping.ExternalPropertyId == property.Id
                && r.EndDate >= Options.Today && r.StartDate < Options.Today.AddDays(Options.HorizonDays))
            .ToListAsync(ct);
        // Heritage oda kalış kuralları (sitede/acentede zorunlu): oda tipine tipteki odaların en sıkı değeri gider, kanal
        // kısıtıyla birleşir — OTA, sitenin reddedeceği bir konaklamayı satmasın (tek odalı tipte birebir).
        var roomRules = await db.StayRestrictions.AsNoTracking()
            .Where(r => r.EndDate >= start && r.StartDate < end).ToListAsync(ct);
        var roomClosures = await db.StayDayClosures.AsNoTracking()
            .Where(c => c.Date >= start && c.Date < end).ToListAsync(ct);
        // OTA'da satılan IVA planları: eşleme satırı korunur; satışta olmayan plan kapalı (stop_sell) gönderilir.
        var typeIds = types.Select(t => t.Id).ToList();
        var soldMappings = await db.ChannelRoomTypeRatePlans.AsNoTracking()
            .Where(m => typeIds.Contains(m.ChannelRoomTypeId)).ToListAsync(ct);
        var ratePlans = soldMappings.Count == 0 ? new Dictionary<int, RatePlan>()
            : await db.RatePlans.AsNoTracking().ToDictionaryAsync(p => p.Id, ct);
        var soldProblems = new List<string>();
        var result = new List<ChannexDay>();
        var withheld = new List<string>();
        foreach (var type in types)
        {
            var members = ActiveMembers(type);
            if (members.Count == 0)
            {
                // Emptied but already-synced type (all rooms moved to another type): close it on the OTA side
                // with availability 0 so nothing oversells. Stock only: no rate and no stay restriction is pushed or
                // read back (the type is not sold; Channex reads stop_sell=true on zero stock anyway). Its sold-plan
                // mappings are skipped as well; mappings and remote objects stay untouched.
                if (type.ExternalRoomTypeId != null && type.ExternalRatePlanId != null)
                    for (var i = 0; i < Options.HorizonDays; i++)
                        result.Add(new ChannexDay(property.Id, type.ExternalRoomTypeId, type.ExternalRatePlanId, Options.Today.AddDays(i), 0, null,
                            StockOnly: true));
                continue;
            }
            if (type.RoomTypeCreatePending || string.IsNullOrWhiteSpace(type.ExternalRoomTypeId)
                || string.IsNullOrWhiteSpace(type.ExternalRatePlanId))
            {
                unmapped.Add(type.Title);
                continue;
            }
            ValidateHomogeneous(type, members);
            var leader = members[0];
            var remoteRoom = remote.RoomTypes.SingleOrDefault(r => r.Id == type.ExternalRoomTypeId);
            var remotePlan = remote.RatePlans.SingleOrDefault(r => r.Id == type.ExternalRatePlanId);
            if (StructureProblem(type, members.Count, leader, remoteRoom, remotePlan) is { } problem)
            {
                // Hiçbir şey gönderilmez; tüm tiplerin sorunları birlikte söylenir.
                structureProblems.Add(problem);
                continue;
            }
            var perPerson = remotePlan!.SellMode == PerPerson;
            // Prices are withheld only when the remote plan cannot carry them exactly: a legacy
            // per_room plan while the price depends on the adult count, or per_person options that no longer cover
            // 1..Capacity. The planner closes the affected room type until corrected prices read back in full.
            var withhold = perPerson ? !HasOccupancyOptions(remotePlan, leader) : ChannexAri.VariesByOccupancy(leader);
            if (withhold) withheld.Add(remotePlan.Id);
            var standardDays = new List<ChannexDay>(Options.HorizonDays);
            for (var i = 0; i < Options.HorizonDays; i++)
            {
                var date = Options.Today.AddDays(i);
                var rule = rules.SingleOrDefault(r => r.ChannelRoomTypeId == type.Id && r.StartDate <= date && r.EndDate >= date);
                var (roomMinStay, roomCta, roomCtd, roomStopSell, roomMaxStay) = ChannexAri.RoomStayRules(members, date, roomRules, roomClosures);
                // Satış durdurma ve en çok gece yalnız oda kurallarından gelir (OTA kısıtı ekranında bu alanlar yok).
                var day = ChannexAri.Calculate(property.Id, type, members, date, reservations, blocks, perPerson)
                    with { MinStayArrival = Math.Max(rule?.MinStayArrival ?? 1, roomMinStay),
                        ClosedToArrival = (rule?.ClosedToArrival ?? false) || roomCta,
                        ClosedToDeparture = (rule?.ClosedToDeparture ?? false) || roomCtd,
                        StopSell = roomStopSell, MaxStay = roomMaxStay };
                standardDays.Add(day);
                result.Add(withhold ? day with { Rate = null, Rates = null } : day);
            }
            // Satılan planlar Standart'ın kişi fiyatlarından (koruma öncesi) türetilir; stok oda tipinde kalır.
            if (soldMappings.Count > 0)
                result.AddRange(SoldPlanDays(type, leader, standardDays, soldMappings, ratePlans, remote, soldProblems));
        }
        if (structureProblems.Count > 0)
            throw new ChannexStagingException("Channex oda/fiyat yapısı IVA ile uyuşmuyor; fiyat/stok gönderilmedi. " + string.Join(" ", structureProblems));
        if (result.Count == 0 && unmapped.Count > 0)
            throw new ChannexStagingException($"Hiçbir oda tipi Channex ile eşleştirilmemiş ({string.Join(", ", unmapped)}). Önce içerik senkronizasyonu yapın.",
                code: ChannexStagingException.SetupIncompleteCode);
        return new(result, withheld, unmapped, unassigned, soldProblems, PrimaryOccupancies(remote));
    }

    // Panelde ve mesajlarda oda tipini tanıtan kısa ad: kod başlıkta yoksa önüne eklenir ("V102 Jakuzili Bungalov Çınar").
    private static string TypeLabel(ChannelRoomType type) =>
        string.IsNullOrWhiteSpace(type.Code) || type.Title.StartsWith(type.Code, StringComparison.OrdinalIgnoreCase)
            ? type.Title : $"{type.Code} {type.Title}";

    /// <summary>Eşlenmiş bir tipin Channex kaydı fiyat/stok taşıyamıyorsa hangi tip, neden ve ne yapılacağı.</summary>
    private static string? StructureProblem(ChannelRoomType type, int memberCount, Room leader,
        ChannexTestRoomType? room, ChannexTestRatePlan? plan)
    {
        var name = TypeLabel(type);
        if (room == null)
            return $"{name}: Channex'te bu oda tipi yok (silinmiş olabilir); Oda Tipleri ekranından 'Yeniden oluştur' çalıştırın.";
        if (room.RoomKind != "room")
            return $"{name}: Channex oda tipi 'room' türünde değil; Channex'te düzeltin.";
        if (room.CountOfRooms != memberCount)
            return $"{name}: Channex'te {room.CountOfRooms} oda, IVA'da {memberCount} oda var; 'İçeriği senkronize et' çalıştırın.";
        if (room.Adults != leader.Capacity)
            return $"{name}: Channex kapasitesi {room.Adults}, IVA kapasitesi {leader.Capacity}; 'İçeriği senkronize et' çalıştırın.";
        if (plan == null)
            return $"{name}: standart fiyat planı Channex'te yok (silinmiş olabilir); Oda Tipleri ekranından 'Yeniden oluştur' çalıştırın.";
        if (plan.RoomTypeId != room.Id)
            return $"{name}: standart fiyat planı Channex'te başka bir oda tipine bağlı; Oda Tipleri ekranını kontrol edin.";
        if (!IsIvaSellMode(plan.SellMode) || plan.RateMode != Manual)
            return $"{name}: Channex fiyat planı IVA'nın manuel standart planı değil; Oda Tipleri ekranını kontrol edin.";
        if (!string.IsNullOrEmpty(plan.Currency) && plan.Currency != "TRY")
            return $"{name}: Channex fiyat planının para birimi TRY değil; Channex'te düzeltin.";
        return null;
    }

    public async Task PlanAsync(ChannelConnection connection, bool forceFull, CancellationToken ct)
    {
        var ownsTransaction = db.Database.CurrentTransaction == null;
        await using var transaction = ownsTransaction ? await db.Database.BeginTransactionAsync(ct) : null;
        // Capture the exact committed events BEFORE reading the snapshot. A concurrent business save
        // gets a new marker and is never swallowed by completion of this planning pass.
        var changes = await db.ChannelSyncOutbox.Where(j => j.ChannelConnectionId == connection.Id
            && j.AggregateType == ChannexChangeCapture.Aggregate && j.Status != ChannelSyncStatus.Completed).ToListAsync(ct);
        var snapshot = await BuildSnapshotAsync(connection, ct);
        await PlanSnapshotAsync(connection, snapshot, forceFull, ct);
        foreach (var change in changes)
        {
            change.Status = ChannelSyncStatus.Completed;
            change.CompletedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        if (transaction != null) await transaction.CommitAsync(ct);
    }

    /// <summary>The worker drains durable business events; a full snapshot is also refreshed once daily, off-peak
    /// (<see cref="FullRefreshDue"/>).</summary>
    public async Task PlanChangesAsync(ChannelConnection connection, CancellationToken ct)
    {
        var state = await StateAsync(connection.Id, ct);
        if (FullRefreshDue(state.LastFullPushAt, DateTime.UtcNow, Options.TimeZoneId, connection.Id)
            || await db.ChannelSyncOutbox.AnyAsync(j => j.ChannelConnectionId == connection.Id
                && j.AggregateType == ChannexChangeCapture.Aggregate && j.Status != ChannelSyncStatus.Completed, ct))
            await PlanAsync(connection, false, ct);
    }

    /// <summary>Günlük tam yenileme penceresi, otelin Channex saat diliminde (Channex: en çok 24 saatte bir, yoğun olmayan saatte).</summary>
    public const int FullRefreshWindowStartHour = 3;
    public const int FullRefreshWindowEndHour = 5;
    /// <summary>Pencere kaçırılırsa (işçi/sunucu kapalı) tam yenileme en geç bu kadar saat sonra yapılır.</summary>
    public const int FullRefreshMaxAgeHours = 48;

    /// <summary>
    /// Tam ARI yenilemesi gerekli mi. Hiç yapılmadıysa ya da bilerek geçersiz kılındıysa (null: ilk eşleme, takvim ufku/saat dilimi
    /// değişimi, içerik senkronu) hemen. Değilse günde bir kez, bağlantının saat diliminde 03:00–05:00 arasında: her bağlantı
    /// pencerenin ilk 90 dakikası içinde kimliğinden türeyen sabit bir dakikada başlar (çok otelli sunucuda aynı anda yığılmasın),
    /// o yerel gün pencere başlangıcından sonra tam gönderim yapılmışsa yeniden yapılmaz. Pencere kaçırılırsa
    /// <see cref="FullRefreshMaxAgeHours"/> saat sonra yapılır.
    /// </summary>
    public static bool FullRefreshDue(DateTime? lastFullPushAtUtc, DateTime nowUtc, string timeZoneId, int connectionId)
    {
        if (lastFullPushAtUtc is not DateTime last) return true;
        last = DateTime.SpecifyKind(last, DateTimeKind.Utc);
        nowUtc = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
        if (last < nowUtc.AddHours(-FullRefreshMaxAgeHours)) return true;
        var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        var localNow = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone);
        var offsetMinutes = (int)((uint)connectionId * 37u % 90u);
        var windowStart = localNow.Date.AddHours(FullRefreshWindowStartHour).AddMinutes(offsetMinutes);
        var windowEnd = localNow.Date.AddHours(FullRefreshWindowEndHour);
        return localNow >= windowStart && localNow < windowEnd && TimeZoneInfo.ConvertTimeFromUtc(last, zone) < windowStart;
    }

    private async Task PlanSnapshotAsync(ChannelConnection connection, ChannexSnapshot snapshot, bool forceFull, CancellationToken ct)
    {
        var ownsTransaction = db.Database.CurrentTransaction == null;
        await using var transaction = ownsTransaction ? await db.Database.BeginTransactionAsync(ct) : null;
        var state = await StateAsync(connection.Id, ct);
        var holds = await OpenSaleHoldsAsync(connection.Id, ct);
        var affected = snapshot.Days.Where(d => snapshot.WithheldRatePlanIds.Contains(d.RatePlanId))
            .Select(d => d.RoomTypeId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var newlyHeld = affected.Where(id => holds.All(h => !string.Equals(h.ExternalReference, id, StringComparison.OrdinalIgnoreCase))).ToList();
        foreach (var roomTypeId in newlyHeld)
        {
            var hold = new ChannelSyncIssue { ChannelConnectionId = connection.Id, IssueType = SaleHoldIssue,
                ExternalReference = roomTypeId, Severity = ChannelSyncIssueSeverity.Error,
                Message = "Kişi başı fiyat doğrulanana kadar bu oda tipi için OTA stoku sıfıra indirme kuyruğa alındı. Gönderim ve Channex geri okuması tamamlanana dek satışın kapandığı varsayılmamalıdır; fiyat tam doğrulanmadan stok yeniden açılmaz." };
            db.ChannelSyncIssues.Add(hold);
            holds.Add(hold);
        }
        var heldRoomIds = holds.Select(h => h.ExternalReference!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var days = ApplySaleHolds(snapshot.Days, heldRoomIds);
        // Do not let a backed-off positive-stock job delay the protective zero. It will be rewritten
        // to zero at send time while retaining its FIFO position and other room-type values.
        if (newlyHeld.Count > 0)
        {
            var pendingStock = await db.ChannelSyncOutbox.Where(j => j.ChannelConnectionId == connection.Id
                && j.Operation == ChannelSyncOperation.Availability && j.Status != ChannelSyncStatus.Completed).ToListAsync(ct);
            foreach (var job in pendingStock) job.AvailableAt = DateTime.UtcNow;
        }
        var full = forceFull || FullRefreshDue(state.LastFullPushAt, DateTime.UtcNow, Options.TimeZoneId, connection.Id);
        var before = JsonSerializer.Deserialize<List<ChannexDay>>(state.PlannedInventoryJson) ?? [];
        var invalidRates = days.Where(d => d.Rate.HasValue && !ChannexAri.HasValidRates(d)).Select(d => d.RatePlanId).Distinct().ToList();
        await SyncIssuesAsync(connection.Id, "rate_validation", invalidRates,
            "Pozitif ve iki ondalık basamaklı olmayan fiyatlar gönderilmedi. Oda/sezon fiyatını düzeltin; stok güncellemeleri devam eder.", ct);
        await SyncIssuesAsync(connection.Id, "rate_structure", snapshot.WithheldRatePlanIds.Distinct().ToList(),
            "Fiyat kişi sayısına göre değişiyor ancak Channex fiyat planı bunu taşıyamıyor (oda başı plan veya eksik kişi seçenekleri). " +
            "Fiyatlar gönderilmedi; etkilenen oda tipleri için OTA stokunu sıfıra indirme kuyruğa alındı. Gönderim ve geri okumayı doğrulayın; içerik senkronizasyonunu çalıştırın.", ct);
        await SyncIssuesAsync(connection.Id, UnmappedTypeIssue, snapshot.UnmappedTypes,
            "Bu oda tipi Channex ile eşleştirilmemiş; OTA'da satılmaz ve stok/fiyatı gönderilmez. Eşleşmiş tiplerin gönderimi sürer. İçerik senkronizasyonunu çalıştırın.", ct,
            ChannelSyncIssueSeverity.Warning);
        await SyncIssuesAsync(connection.Id, UnassignedRoomIssue, snapshot.UnassignedRooms,
            "Bu oda hiçbir oda tipine atanmamış; OTA'da satılmaz. Eşleşmiş tiplerin gönderimi sürer. Odayı bir tipe atayın veya içerik senkronizasyonunu çalıştırın.", ct,
            ChannelSyncIssueSeverity.Warning);
        await SyncIssuesAsync(connection.Id, SoldPlanStructureIssue, snapshot.SoldPlanProblems ?? [],
            "OTA'da satılan bir IVA fiyat planının Channex karşılığı bulunamadı ya da kişi başı manuel TRY planı değil. Bu plana fiyat/kısıt " +
            "gönderilmiyor; Standart plan ve stok gönderimi sürer. 'İçeriği senkronize et' ile planı yeniden oluşturun ve OTA eşlemesini kontrol edin.", ct,
            ChannelSyncIssueSeverity.Warning);
        foreach (var batch in ChannexAri.Delta(days, before, Options.Today, full))
            db.ChannelSyncOutbox.Add(new ChannelSyncOutbox { ChannelConnectionId = connection.Id,
                Operation = batch.Endpoint == "availability" ? ChannelSyncOperation.Availability : ChannelSyncOperation.RatesAndRestrictions,
                IdempotencyKey = "channex:" + Guid.NewGuid().ToString("N"), PayloadJson = JsonSerializer.Serialize(batch),
                AvailableAt = DateTime.UtcNow.AddSeconds(5) });
        state.PlannedInventoryJson = JsonSerializer.Serialize(days);
        if (full) state.LastFullPushAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        if (transaction != null) await transaction.CommitAsync(ct);
    }

    private async Task<List<ChannelSyncIssue>> OpenSaleHoldsAsync(int connectionId, CancellationToken ct) =>
        await db.ChannelSyncIssues.Where(i => i.ChannelConnectionId == connectionId && i.IssueType == SaleHoldIssue && !i.IsResolved).ToListAsync(ct);

    private static List<ChannexDay> ApplySaleHolds(IEnumerable<ChannexDay> days, HashSet<string> heldRoomIds) =>
        days.Select(d => heldRoomIds.Contains(d.RoomTypeId) ? d with { Availability = 0 } : d).ToList();


    // One open issue per affected rate plan; issues resolve themselves once the condition clears.
    private async Task SyncIssuesAsync(int connectionId, string issueType, IReadOnlyCollection<string> ratePlanIds, string message, CancellationToken ct,
        ChannelSyncIssueSeverity severity = ChannelSyncIssueSeverity.Error)
    {
        var open = await db.ChannelSyncIssues.Where(i => i.ChannelConnectionId == connectionId && i.IssueType == issueType && !i.IsResolved).ToListAsync(ct);
        foreach (var planId in ratePlanIds.Where(id => open.All(i => i.ExternalReference != id)))
            db.ChannelSyncIssues.Add(new ChannelSyncIssue { ChannelConnectionId = connectionId, IssueType = issueType, ExternalReference = planId,
                Severity = severity, Message = message });
        foreach (var issue in open.Where(i => !ratePlanIds.Contains(i.ExternalReference!))) { issue.IsResolved = true; issue.ResolvedAt = DateTime.UtcNow; }
    }

    public async Task<string?> SendPendingAsync(ChannelConnection connection, CancellationToken ct)
    {
        var heldRoomIds = (await OpenSaleHoldsAsync(connection.Id, ct)).Select(h => h.ExternalReference!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Separate FIFO streams: a price failure cannot block stock changes; order is preserved within each stream.
        foreach (var operation in new[] { ChannelSyncOperation.Availability, ChannelSyncOperation.RatesAndRestrictions })
        {
        var queue = await db.ChannelSyncOutbox.Where(j => j.ChannelConnectionId == connection.Id && j.Operation == operation && j.Status != ChannelSyncStatus.Completed)
            .OrderBy(j => j.Id).Take(20).ToListAsync(ct);
        foreach (var job in queue)
        {
            if (job.AvailableAt > DateTime.UtcNow) break; // Preserve FIFO: an old retry must never overwrite newer inventory.
            // Channex allows 10 requests/minute/property for each ARI endpoint. Count durable
            // attempts (including uncertain failures) and reserve one slot for other producers.
            // The connection lock serializes IVA senders; a deferred head keeps FIFO intact.
            var recent = await db.ChannelSyncOutbox.CountAsync(j => j.ChannelConnectionId == connection.Id
                && j.Operation == operation && j.ProcessingStartedAt > DateTime.UtcNow.AddMinutes(-1), ct);
            if (recent >= 9) break;
            job.Status = ChannelSyncStatus.Processing; job.ProcessingStartedAt = DateTime.UtcNow; job.AttemptCount++;
            await db.SaveChangesAsync(ct);
            try
            {
                var batch = JsonSerializer.Deserialize<ChannexAriBatch>(job.PayloadJson!)!;
                var values = FilterPast(batch.Values, Options.Today);
                if (operation == ChannelSyncOperation.Availability && heldRoomIds.Count > 0)
                    foreach (var value in values)
                        if (value.TryGetValue("room_type_id", out var roomTypeId) && heldRoomIds.Contains(roomTypeId.ToString()!))
                            value["availability"] = 0;
                if (values.Count > 0)
                {
                    var response = await client.SendAsync(Options.Environment, HttpMethod.Post, batch.Endpoint, Options.ApiKey, new { values }, ct);
                    // Keep the legacy Endpoint/Values shape so queued jobs remain readable across upgrades.
                    job.PayloadJson = JsonSerializer.Serialize(batch with { Values = values, TaskIds = ChannexTaskEvidence.FromResponse(response) });
                }
                job.Status = ChannelSyncStatus.Completed; job.CompletedAt = DateTime.UtcNow; job.LastError = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                job.Status = ChannelSyncStatus.Failed;
                job.AvailableAt = DateTime.UtcNow.AddSeconds(Math.Min(900, Math.Max(60, 15 * Math.Pow(2, Math.Min(job.AttemptCount, 6)))));
                job.LastError = ex is ChannexStagingException ? Cut(ex.Message, 1900) : "Gönderim tamamlanamadı. Kuyruk yeniden deneyecek.";
                await db.SaveChangesAsync(ct);
                break;
            }
            await db.SaveChangesAsync(ct);
        }
        }
        // A failed FIFO head still makes the stage unsuccessful while its retry is backed off.
        return await db.ChannelSyncOutbox.Where(j => j.ChannelConnectionId == connection.Id && j.Status == ChannelSyncStatus.Failed
                && (j.Operation == ChannelSyncOperation.Availability || j.Operation == ChannelSyncOperation.RatesAndRestrictions))
            .OrderByDescending(j => j.LastError == ChannexCycleHealth.ApiKeyError).ThenBy(j => j.Id)
            .Select(j => j.LastError ?? "Channex gönderim kuyruğunda başarısız işler var.").FirstOrDefaultAsync(ct);
    }

    // A held room is reopened only after every queued ARI update has completed and the complete configured
    // horizon reads back with zero stock and the exact current price for every day. A per_person plan's scalar read
    // releases only when it equals the plan's primary-occupancy price (all Channex can show); other partial reads do not.
    public async Task<bool> TryReleaseSaleHoldsAsync(ChannelConnection connection, CancellationToken ct)
    {
        var holds = await OpenSaleHoldsAsync(connection.Id, ct);
        if (holds.Count == 0 || await db.ChannelSyncOutbox.AnyAsync(j => j.ChannelConnectionId == connection.Id
                && j.Status != ChannelSyncStatus.Completed, ct)) return false;
        var state = await StateAsync(connection.Id, ct);
        if (state.LastReadbackAt is { } checkedAt && checkedAt > DateTime.UtcNow.AddMinutes(-15)) return false;
        var snapshot = await BuildSnapshotAsync(connection, ct);
        var heldIds = holds.Select(h => h.ExternalReference!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var heldDays = snapshot.Days.Where(d => heldIds.Contains(d.RoomTypeId)).ToList();
        var withheld = snapshot.WithheldRatePlanIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Satışa kapalı ek planın fiyatı yoktur (bilerek); yalnız satılan günlerin fiyatı doğrulanır.
        if (heldDays.Count == 0 || heldDays.Any(d => withheld.Contains(d.RatePlanId) || !d.PlanClosed && !d.StockOnly && (d.Rate == null || !ChannexAri.HasValidRates(d))))
            return false;
        var last = Options.Today.AddDays(Options.HorizonDays - 1);
        var query = $"filter[property_id]={Guid.Parse(Options.PropertyId):D}&filter[date][gte]={Options.Today:yyyy-MM-dd}&filter[date][lte]={last:yyyy-MM-dd}";
        var availability = await client.SendAsync(Options.Environment, HttpMethod.Get, "availability?" + query, Options.ApiKey, null, ct);
        var rates = await client.SendAsync(Options.Environment, HttpMethod.Get, "restrictions?" + query + "&filter[restrictions]=rate", Options.ApiKey, null, ct);
        var stayRestrictions = await client.SendAsync(Options.Environment, HttpMethod.Get,
            "restrictions?" + query + "&filter[restrictions]=" + StayRestrictionFields, Options.ApiKey, null, ct);
        state.LastReadbackAt = DateTime.UtcNow;
        var exact = heldDays.All(day =>
        {
            var date = day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return availability.TryGetProperty("data", out var stockData) && stockData.TryGetProperty(day.RoomTypeId, out var room)
                && room.TryGetProperty(date, out var stock) && stock.ValueKind == JsonValueKind.Number && stock.GetInt32() == 0
                && (day.PlanClosed || day.StockOnly
                    || CompareRate(rates, day, date, snapshot.PrimaryOccupancy(day)) is RateReadback.Full or RateReadback.PrimaryOnly)
                // Stok burada 0 olarak doğrulandı: Channex'in bu gecede okuduğu stop_sell=true uyuşmazlık değildir.
                && (day.StockOnly || CompareStayRestrictions(stayRestrictions, day, date, zeroStock: true).Status == StayReadback.Full);
        });
        if (!exact)
        {
            state.LastReadbackStatus = new ChannexReadbackResult(ChannexReadbackStatus.Failed, [], []).StatusKey;
            state.LastReadbackError = "Satış koruması için sıfır stok, fiyat ve konaklama kısıtları tam doğrulanamadı.";
            await db.SaveChangesAsync(ct);
            return false;
        }
        await db.SaveChangesAsync(ct);
        // The price source can change while the remote read runs. Re-read it from the database (the
        // first query is tracked) before release; a changed day remains closed until a new verification.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.ChangeTracker.Clear();
        var current = await BuildSnapshotAsync(connection, ct);
        var currentHolds = await OpenSaleHoldsAsync(connection.Id, ct);
        var currentWithheld = current.WithheldRatePlanIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var currentDays = current.Days.Where(d => heldIds.Contains(d.RoomTypeId)).ToList();
        if (!heldIds.SetEquals(currentHolds.Select(h => h.ExternalReference!)) || currentDays.Count != heldDays.Count
            || currentDays.Any(d => currentWithheld.Contains(d.RatePlanId))
            || !SameHeldDays(heldDays, currentDays)) return false;
        foreach (var hold in currentHolds) { hold.IsResolved = true; hold.ResolvedAt = DateTime.UtcNow; }
        await db.SaveChangesAsync(ct);
        await PlanSnapshotAsync(connection, current, true, ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    private static bool SameHeldDays(IReadOnlyList<ChannexDay> verified, IReadOnlyList<ChannexDay> current)
    {
        var byKey = verified.ToDictionary(d => (d.RoomTypeId, d.RatePlanId, d.Date));
        return current.All(day => byKey.TryGetValue((day.RoomTypeId, day.RatePlanId, day.Date), out var before)
            && before.PropertyId == day.PropertyId && before.Availability == day.Availability && before.Rate == day.Rate
            && before.MinStayArrival == day.MinStayArrival && before.ClosedToArrival == day.ClosedToArrival
            && before.ClosedToDeparture == day.ClosedToDeparture && before.StopSell == day.StopSell && before.MaxStay == day.MaxStay
            && before.PlanClosed == day.PlanClosed
            && (before.Rates == null ? day.Rates == null : day.Rates != null && before.Rates.SequenceEqual(day.Rates)));
    }

    /// <summary>Mismatch text when the read-back failed, otherwise null. A partial read-back is not a mismatch, but it
    /// is not recorded as fully verified either (see <see cref="VerifyDetailedAsync"/>).</summary>
    public async Task<string?> VerifyAsync(ChannelConnection connection, CancellationToken ct)
    {
        var result = await VerifyDetailedAsync(connection, ct);
        return result.Status == ChannexReadbackStatus.Failed ? result.Summary : null;
    }

    /// <summary>Reads sample days back and classifies them. Full: every pushed value, including every occupancy price,
    /// read back equal. Partial: nothing contradicts the push, but some prices are unverified: occupancy prices that
    /// were not visible (e.g. only a scalar rate came back for a per_person plan) or prices withheld by the snapshot
    /// guard (never sent, so only stock was compared). FullPrimary: nothing partial except per_person days whose lone
    /// scalar equals the plan's primary-occupancy price (Channex reads per_person plans back that way; the other
    /// occupancy prices are sent but cannot be read through the API). Failed: a mismatch or an unreadable value. Channex
    /// does not document the per-person read shape, so none is assumed; the result is stored on the sync state.</summary>
    public async Task<ChannexReadbackResult> VerifyDetailedAsync(ChannelConnection connection, CancellationToken ct)
    {
        var snapshot = await BuildSnapshotAsync(connection, ct);
        var heldIds = (await OpenSaleHoldsAsync(connection.Id, ct)).Select(h => h.ExternalReference!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var withheld = snapshot.WithheldRatePlanIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sample = ApplySaleHolds(snapshot.Days.Where(d => d.Date <= Options.Today.AddDays(2)), heldIds).ToList();
        var query = $"filter[property_id]={Guid.Parse(Options.PropertyId):D}&filter[date][gte]={Options.Today:yyyy-MM-dd}&filter[date][lte]={sample.Max(d => d.Date):yyyy-MM-dd}";
        var availability = await client.SendAsync(Options.Environment, HttpMethod.Get, "availability?" + query, Options.ApiKey, null, ct);
        var rates = await client.SendAsync(Options.Environment, HttpMethod.Get, "restrictions?" + query + "&filter[restrictions]=rate", Options.ApiKey, null, ct);
        var stayRestrictions = await client.SendAsync(Options.Environment, HttpMethod.Get,
            "restrictions?" + query + "&filter[restrictions]=" + StayRestrictionFields, Options.ApiKey, null, ct);
        var errors = new List<string>();
        var partialDates = new SortedSet<string>(StringComparer.Ordinal);
        var partialStayDates = new SortedSet<string>(StringComparer.Ordinal);
        var withheldDates = new SortedSet<string>(StringComparer.Ordinal);
        var primaryOnlyDates = new SortedSet<string>(StringComparer.Ordinal);
        // Konaklama kısıtı uyuşmazlıkları oda tipi/plan ve alan başına toplanır; özet hangi tip, plan, alan ve değer olduğunu
        // söyler (önceden yalnız tarih vardı ve 13 tip × 3 gün aynı satırı tekrarlıyordu).
        var stayMismatches = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var typeTitles = await ReadbackTypeTitlesAsync(connection.Id, ct);
        foreach (var day in sample)
        {
            var date = day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            // Stok oda tipi başına bir kez (Standart günde) karşılaştırılır; ek plan satırları plan kimliğini taşır.
            var where = day.LocalRatePlanId is { } localPlan ? $"{date} (fiyat planı #{localPlan})" : date;
            if (day.LocalRatePlanId == null && (!availability.TryGetProperty("data", out var stockData) || stockData.ValueKind != JsonValueKind.Object
                || !stockData.TryGetProperty(day.RoomTypeId, out var room) || room.ValueKind != JsonValueKind.Object
                || !room.TryGetProperty(date, out var actualAvailability) || actualAvailability.ValueKind != JsonValueKind.Number
                || !actualAvailability.TryGetInt32(out var stock) || stock != day.Availability))
                errors.Add($"{date}: stok uyuşmuyor");
            // Boşaltılmış tip yalnız stok taşır: kısıt ve fiyat gönderilmez, karşılaştırılmaz.
            var stay = day.StockOnly ? new StayComparison(StayReadback.Full)
                : CompareStayRestrictions(stayRestrictions, day, date, ZeroStock(availability, day, date));
            switch (stay.Status)
            {
                case StayReadback.Mismatch:
                    var label = typeTitles.GetValueOrDefault(day.RoomTypeId, day.RoomTypeId)
                        + (day.LocalRatePlanId is { } plan ? $" (fiyat planı #{plan})" : "");
                    var key = $"{label}: konaklama kısıtları uyuşmuyor ({stay.Field} beklenen {stay.Expected}, okunan {stay.Actual})";
                    if (!stayMismatches.TryGetValue(key, out var dates)) stayMismatches[key] = dates = new SortedSet<string>(StringComparer.Ordinal);
                    dates.Add(date);
                    break;
                case StayReadback.Partial: partialStayDates.Add(date); break;
            }
            if (day.Rate == null)
            {
                // A withheld price was never sent, so nothing about it is verified; an emptied type has no price by design.
                if (withheld.Contains(day.RatePlanId)) withheldDates.Add(date);
                continue;
            }
            switch (CompareRate(rates, day, date, snapshot.PrimaryOccupancy(day)))
            {
                case RateReadback.Mismatch: errors.Add($"{where}: fiyat uyuşmuyor"); break;
                case RateReadback.Unreadable: errors.Add($"{where}: fiyat geri okunamadı"); break;
                case RateReadback.Partial: partialDates.Add(date); break;
                case RateReadback.PrimaryOnly: primaryOnlyDates.Add(date); break;
            }
        }
        errors.AddRange(stayMismatches.Select(m => $"{string.Join(", ", m.Value)} · {m.Key}"));
        var notes = new List<string>();
        if (partialDates.Count > 0)
            notes.Add($"Kısmi doğrulama ({string.Join(", ", partialDates)}): Channex geri okumasında kişi başı fiyatların yalnız bir kısmı görüldü; " +
                "görülenler eşleşiyor, görünmeyen kişi sayılarının fiyatı doğrulanmadı.");
        if (partialStayDates.Count > 0)
            notes.Add($"Kısıt doğrulaması kısmi ({string.Join(", ", partialStayDates)}): Channex geri okumasında bazı konaklama kısıtları görülemedi.");
        if (withheldDates.Count > 0)
            notes.Add($"Fiyat doğrulanmadı ({string.Join(", ", withheldDates)}): fiyatlar kişi sayısına göre değiştiği ve Channex planı bunu " +
                "taşıyamadığı için gönderilmiyor ('rate_structure' uyarısı); bu günlerde yalnız stok doğrulandı.");
        // Gerçek kısmi nedenler (yukarıdaki notlar) varsa durum Kısmi kalır; ana kişi notu yalnız bilgi olarak eklenir.
        var partial = notes.Count > 0;
        if (primaryOnlyDates.Count > 0)
            notes.Add($"Ana kişi fiyatı doğrulandı ({string.Join(", ", primaryOnlyDates)}): Channex okumada yalnız ana kişi sayısının " +
                "fiyatını gösteriyor; diğer kişi fiyatları gönderildi ama API'den okunamıyor.");
        var checkedAt = DateTime.UtcNow;
        var details = await ReadbackDetailsAsync(connection.Id, checkedAt, sample, availability, rates, stayRestrictions, withheld,
            snapshot.PrimaryOccupancy, ct);
        var result = new ChannexReadbackResult(
            errors.Count > 0 ? ChannexReadbackStatus.Failed : partial ? ChannexReadbackStatus.Partial
                : primaryOnlyDates.Count > 0 ? ChannexReadbackStatus.FullPrimary : ChannexReadbackStatus.Full,
            errors, notes) { Details = details };
        var state = await StateAsync(connection.Id, ct);
        state.LastReadbackAt = checkedAt;
        state.LastReadbackStatus = result.StatusKey;
        state.LastReadbackError = result.Summary is { } summary ? Cut(summary, 1900) : null;
        await db.SaveChangesAsync(ct);
        return result;
    }

    /// <summary>Read-back stage of a runtime cycle: sale-hold release, then (once every queued job completed and the
    /// 15-minute window passed) verification. Returns null, or the failure text when Channex rejected or could not answer
    /// a read (HTTP error, warnings on a GET). The failure is stored as a failed read-back (panel badge,
    /// LastReadbackError) and stamps LastReadbackAt, so it is retried after the window. Before this, the exception left
    /// before LastReadbackAt was written: the cycle failed every minute and the reason was recorded nowhere.
    /// A held room stays closed (stock 0) until a later release succeeds.</summary>
    public async Task<string?> RunReadbackStageAsync(ChannelConnection connection, CancellationToken ct)
    {
        try
        {
            await TryReleaseSaleHoldsAsync(connection, ct);
            var state = await StateAsync(connection.Id, ct);
            if (!await db.ChannelSyncOutbox.AnyAsync(j => j.ChannelConnectionId == connection.Id && j.Status != ChannelSyncStatus.Completed, ct)
                && (state.LastReadbackAt == null || state.LastReadbackAt < DateTime.UtcNow.AddMinutes(-15)))
                return await VerifyAsync(connection, ct);
            return null;
        }
        catch (ChannexStagingException ex) when (!ex.IsLockBusy)
        {
            await RecordReadbackFailureAsync(connection.Id, ex.Message, ct);
            return ex.Message;
        }
    }

    private async Task RecordReadbackFailureAsync(int connectionId, string error, CancellationToken ct)
    {
        // A failed sale-hold release may leave tracked rows from a rolled-back transaction; only the state is written.
        db.ChangeTracker.Clear();
        var state = await StateAsync(connectionId, ct);
        state.LastReadbackAt = DateTime.UtcNow;
        state.LastReadbackStatus = new ChannexReadbackResult(ChannexReadbackStatus.Failed, [], []).StatusKey;
        state.LastReadbackError = Cut("Geri okuma tamamlanamadı: " + error, 1900);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>PrimaryOnly: per_person günde yalnız skaler geldi ve planın ana kişi sayısının fiyatına eşit.</summary>
    private enum RateReadback { Full, Partial, Mismatch, Unreadable, PrimaryOnly }
    private enum StayReadback { Full, Partial, Mismatch }

    /// <summary>Stay restrictions IVA pushes and reads back (GET /restrictions <c>filter[restrictions]</c>).</summary>
    internal const string StayRestrictionFields = "min_stay_arrival,closed_to_arrival,closed_to_departure,stop_sell,max_stay";

    private static int? ReadMaxStay(JsonElement value) =>
        value.ValueKind == JsonValueKind.Null ? 0
        : value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var nights) ? nights : null;

    /// <summary>Konaklama kısıtı karşılaştırması; uyuşmazlıkta ilk ayrışan alan ve beklenen/okunan değer.</summary>
    private sealed record StayComparison(StayReadback Status, string? Field = null, string? Expected = null, string? Actual = null);

    private static StayComparison StayMismatch(string field, object expected, object actual) =>
        new(StayReadback.Mismatch, field, StayValue(expected), StayValue(actual));
    private static string StayValue(object value) =>
        value is bool flag ? flag ? "true" : "false" : Convert.ToString(value, CultureInfo.InvariantCulture)!;

    /// <summary>
    /// Channex, stoğu 0 olan gecede (rezervasyonla dolu ya da boşaltılmış oda tipi) <c>stop_sell</c>'i <c>true</c> okur;
    /// gönderilen <c>stop_sell:false</c> bu gecede görünmez (SampleHouse 15.09.2026 canlı gözlemi; SaaS'ta channex-test2'nin
    /// 13 boş tipi ve defne-villa'nın dolu gecesi). O gecede satış zaten kapalıdır, bu yüzden okunan <c>true</c> uyuşmazlık
    /// sayılmaz. Stok Channex'ten okunabiliyorsa o değer, okunamıyorsa IVA'nın beklediği stok esas alınır.
    /// </summary>
    private static bool ZeroStock(JsonElement availability, ChannexDay day, string date)
    {
        var stock = ReadbackValue(availability, day.RoomTypeId, date);
        return stock.ValueKind == JsonValueKind.Number && stock.TryGetInt32(out var value) ? value == 0 : day.Availability == 0;
    }

    private static StayComparison CompareStayRestrictions(JsonElement response, ChannexDay day, string date, bool zeroStock)
    {
        if (!response.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty(day.RatePlanId, out var plan) || plan.ValueKind != JsonValueKind.Object
            || !plan.TryGetProperty(date, out var actual) || actual.ValueKind != JsonValueKind.Object)
            return new(StayReadback.Partial);
        var partial = false;
        if (actual.TryGetProperty("min_stay_arrival", out var min))
        {
            if (min.ValueKind != JsonValueKind.Number || !min.TryGetInt32(out var nights)) partial = true;
            else if (nights != day.MinStayArrival) return StayMismatch("min_stay_arrival", day.MinStayArrival, nights);
        }
        else if (day.MinStayArrival != 1) partial = true;
        if (actual.TryGetProperty("closed_to_arrival", out var cta))
        {
            if (cta.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) partial = true;
            else if (cta.GetBoolean() != day.ClosedToArrival) return StayMismatch("closed_to_arrival", day.ClosedToArrival, cta.GetBoolean());
        }
        else if (day.ClosedToArrival) partial = true;
        if (actual.TryGetProperty("closed_to_departure", out var ctd))
        {
            if (ctd.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) partial = true;
            else if (ctd.GetBoolean() != day.ClosedToDeparture) return StayMismatch("closed_to_departure", day.ClosedToDeparture, ctd.GetBoolean());
        }
        else if (day.ClosedToDeparture) partial = true;
        if (actual.TryGetProperty("stop_sell", out var stop))
        {
            if (stop.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) partial = true;
            else if (stop.GetBoolean() != day.StopSell && !(stop.GetBoolean() && zeroStock))
                return StayMismatch("stop_sell", day.StopSell, stop.GetBoolean());
        }
        else if (day.StopSell) partial = true;
        if (actual.TryGetProperty("max_stay", out var max))
        {
            // Channex reads "no maximum" back as 0 (null is accepted as the same default).
            if (ReadMaxStay(max) is not int maxStay) partial = true;
            else if (maxStay != day.MaxStay) return StayMismatch("max_stay", day.MaxStay, maxStay);
        }
        else if (day.MaxStay != 0) partial = true;
        return new(partial ? StayReadback.Partial : StayReadback.Full);
    }

    private static RateReadback CompareRate(JsonElement response, ChannexDay day, string date, int? primaryOccupancy)
    {
        if (!response.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty(day.RatePlanId, out var plan) || plan.ValueKind != JsonValueKind.Object
            || !plan.TryGetProperty(date, out var actual) || actual.ValueKind != JsonValueKind.Object)
            return RateReadback.Unreadable;
        if (day.Rates == null) // per_room: the documented scalar rate is the whole price
            return actual.TryGetProperty("rate", out var rate) && TryMajor(rate, out var value)
                ? value == day.Rate ? RateReadback.Full : RateReadback.Mismatch
                : RateReadback.Unreadable;

        var read = ReadOccupancyRates(actual);
        if (read.Count > 0)
        {
            foreach (var (occupancy, major) in read)
            {
                var expected = day.Rates.FirstOrDefault(r => r.Occupancy == occupancy);
                if (expected == null || expected.Rate != major) return RateReadback.Mismatch;
            }
            return day.Rates.All(r => read.ContainsKey(r.Occupancy)) ? RateReadback.Full : RateReadback.Partial;
        }
        // Only a scalar came back. Channex reads a per_person plan back as the scalar rate of its primary option, so the
        // scalar is compared with the primary-occupancy price only. When the primary is unknown it proves at most one price.
        if (actual.TryGetProperty("rate", out var scalar) && TryMajor(scalar, out var scalarMajor))
        {
            if (PrimaryRate(day, primaryOccupancy) is { } primaryRate)
                return scalarMajor != primaryRate ? RateReadback.Mismatch
                    : day.Rates.All(r => r.Occupancy == primaryOccupancy) ? RateReadback.Full : RateReadback.PrimaryOnly;
            return day.Rates.Any(r => r.Rate == scalarMajor) ? RateReadback.Partial : RateReadback.Mismatch;
        }
        return RateReadback.Unreadable;
    }

    /// <summary>Planın ana kişi sayısı için IVA'nın gönderdiği fiyat; ana kişi bilinmiyor ya da gönderilenler arasında
    /// yoksa null.</summary>
    private static decimal? PrimaryRate(ChannexDay day, int? primaryOccupancy) =>
        primaryOccupancy is { } occupancy ? day.Rates?.FirstOrDefault(r => r.Occupancy == occupancy)?.Rate : null;

    // Accepts per-occupancy values as an array of {occupancy, rate} or an object keyed by occupancy (major units, like
    // the documented scalar read). Any other shape yields nothing, which leaves the day at best partially verified.
    private static Dictionary<int, decimal> ReadOccupancyRates(JsonElement actual)
    {
        var read = new Dictionary<int, decimal>();
        if (!actual.TryGetProperty("rates", out var list)) return read;
        if (list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("occupancy", out var occupancy) && TryOccupancy(occupancy, out var adults)
                    && item.TryGetProperty("rate", out var value) && TryMajor(value, out var major))
                    read[adults] = major;
        }
        else if (list.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in list.EnumerateObject())
                if (int.TryParse(property.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var adults) && TryMajor(property.Value, out var major))
                    read[adults] = major;
        }
        return read;
    }

    private static bool TryOccupancy(JsonElement value, out int occupancy)
    {
        occupancy = 0;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetInt32(out occupancy),
            JsonValueKind.String => int.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out occupancy),
            _ => false
        };
    }

    private static bool TryMajor(JsonElement value, out decimal major) =>
        decimal.TryParse(value.ToString(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out major);

    // Older FIFO jobs can reference replaced/deleted remote IDs and block the corrective full push. Only jobs whose
    // payload names one of those IDs are marked superseded; a force-full plan recreates current values.
    private async Task SupersedeStaleJobsAsync(int connectionId, IEnumerable<string?> staleRemoteIds, CancellationToken ct)
    {
        var staleIds = staleRemoteIds.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).ToArray();
        if (staleIds.Length == 0) return;
        var pending = await db.ChannelSyncOutbox.Where(j => j.ChannelConnectionId == connectionId
            && j.Status != ChannelSyncStatus.Completed).ToListAsync(ct);
        foreach (var job in pending.Where(j => staleIds.Any(id =>
            (j.PayloadJson ?? string.Empty).Contains(id, StringComparison.OrdinalIgnoreCase))))
        {
            job.Status = ChannelSyncStatus.Completed;
            job.CompletedAt = DateTime.UtcNow;
            job.LastError = null;
        }
    }

    public async Task<ChannexSyncState> StateAsync(int connectionId, CancellationToken ct)
    {
        var pending = db.ChannexSyncStates.Local.SingleOrDefault(s => s.ChannelConnectionId == connectionId);
        if (pending != null) return pending;
        var state = await db.ChannexSyncStates.SingleOrDefaultAsync(s => s.ChannelConnectionId == connectionId, ct);
        if (state != null) return state;
        state = new ChannexSyncState { ChannelConnectionId = connectionId };
        db.ChannexSyncStates.Add(state);
        return state;
    }

    public static List<Dictionary<string, object>> FilterPast(IReadOnlyList<Dictionary<string, object>> values, DateOnly today)
    {
        var result = new List<Dictionary<string, object>>();
        foreach (var value in values)
        {
            var from = DateOnly.ParseExact(value["date_from"].ToString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var to = DateOnly.ParseExact(value["date_to"].ToString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (to < today) continue;
            var copy = new Dictionary<string, object>(value);
            if (from < today) copy["date_from"] = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            result.Add(copy);
        }
        return result;
    }

    private static List<Room> ActiveMembers(ChannelRoomType type) =>
        type.Members.Where(m => m.IsActive && m.Room.IsActive).Select(m => m.Room).OrderBy(r => r.RoomCode).ToList();

    private static void ValidateHomogeneous(ChannelRoomType type, IReadOnlyList<Room> members)
    {
        foreach (var room in members) ValidateLocalRoom(room);
        var leader = members[0];
        if (members.Any(r => r.Capacity != leader.Capacity || r.BaseGuestCount != leader.BaseGuestCount || r.ExtraGuestPrice != leader.ExtraGuestPrice))
            throw new ChannexStagingException($"{type.Title}: oda tipindeki odalar aynı kapasite ve occupancy'ye sahip olmalıdır. Farklı olanları ayrı bir oda tipine alın.");
    }

    private static void ValidateLocalRoom(Room room)
    {
        if (room.Capacity < 1 || room.BaseGuestCount < 1)
            throw new ChannexStagingException($"{room.RoomCode}: Channex için oda kapasitesi ve standart kişi sayısı en az 1 olmalıdır.");
        if (room.ExtraGuestPrice < 0 || decimal.Round(room.ExtraGuestPrice, 2) != room.ExtraGuestPrice)
            throw new ChannexStagingException($"{room.RoomCode}: ek kişi ücreti negatif olamaz ve en fazla iki ondalık basamak içerebilir.");
    }

    /// <summary>
    /// Oluşturulacak oda tipinin başlığı property'de IVA'ya ait olmayan bir kayıtta (ör. Channex'te elle açılmış) varsa,
    /// Channex POST'u 422 ile reddeder. Yazımdan önce anlaşılır bir hatayla durulur. Böyle bir kayıt sahiplenilmez:
    /// sahiplik yalnız IVA'nın kendi oluşturma kanıtıyla kurulur (baseline dışı + imza eşleşmesi).
    /// </summary>
    private async Task EnsureRoomTitleFreeAsync(ChannelRoomType type, ChannexInventory inventory, CancellationToken ct, string lead = "")
    {
        var title = Cut(type.Title, 255).Trim();
        var owned = (await db.ChannelRoomTypes
                .Where(t => t.ChannelPropertyMappingId == type.ChannelPropertyMappingId && t.ExternalRoomTypeId != null)
                .Select(t => t.ExternalRoomTypeId!).ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (inventory.RoomTypes.Any(r => !owned.Contains(r.Id) && string.Equals(r.Title.Trim(), title, StringComparison.CurrentCultureIgnoreCase)))
            throw new ChannexStagingException(lead + $"Channex'te \"{title}\" adlı bir oda tipi zaten var ve IVA'ya ait değil (Channex'te elle açılmış olabilir). " +
                "Channex'te o oda tipini (ve varsa fiyat planlarını) silin ya da yeniden adlandırın, sonra içeriği yeniden senkronize edin. Bu oda tipi için Channex'e bir şey gönderilmedi.");
    }

    private static ChannexContentState ContentState(ChannelRoomType type, ChannexInventory inventory)
    {
        if (type.RoomTypeCreatePending || type.RatePlanCreatePending)
            return ChannexContentState.ReconciliationRequired;
        if (string.IsNullOrWhiteSpace(type.ExternalRoomTypeId) || string.IsNullOrWhiteSpace(type.ExternalRatePlanId))
            return ChannexContentState.New;
        var room = inventory.RoomTypes.SingleOrDefault(r => r.Id == type.ExternalRoomTypeId);
        if (room == null) return ChannexContentState.RoomTypeMissing;
        var plan = inventory.RatePlans.SingleOrDefault(r => r.Id == type.ExternalRatePlanId);
        if (plan == null) return ChannexContentState.RatePlanMissing;
        return plan.RoomTypeId == room.Id ? ChannexContentState.Healthy : ChannexContentState.Mismatch;
    }

    private async Task<string> CreateRoomTypeAsync(ChannelRoomType type, ChannexInventory before,
        ChannexTestProperty property, object attributes, string title, int count, int adults, CancellationToken ct)
    {
        // Durable ownership evidence committed BEFORE the POST: the pre-POST remote id set (baseline) and a
        // signature of exactly what we send. A record is provably "ours" only if it is absent from the
        // baseline, matches the signature and is unclaimed — so a lost/ambiguous response never causes a
        // blind re-POST and never adopts a pre-existing or foreign record. Survives a process restart.
        type.RoomTypeCreatePending = true;
        type.RoomTypeCreateBaselineJson = JsonSerializer.Serialize(before.RoomTypes.Select(r => r.Id).ToArray());
        type.RoomTypeCreateSignature = RoomSignature(title, count, adults);
        await db.SaveChangesAsync(ct);
        try
        {
            var response = await client.SendAsync(Options.Environment, HttpMethod.Post, "room_types", Options.ApiKey,
                new { room_type = attributes }, ct);
            type.ExternalRoomTypeId = ResponseId(response);
            await db.SaveChangesAsync(ct);
            return type.ExternalRoomTypeId;
        }
        catch (ChannexStagingException ex) when (ex.IsKnownRejected)
        {
            ClearRoomPending(type); // definite 4xx rejection: the create did not happen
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
                var candidates = await OwnedRoomCandidatesAsync(type, after, ct);
                if (candidates.Count == 1)
                {
                    type.ExternalRoomTypeId = candidates[0].Id;
                    await db.SaveChangesAsync(ct);
                    return candidates[0].Id;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* keep the durable pending flag + evidence; the next controlled action reconciles */ }
            throw new ChannexStagingException($"{type.Title}: Channex oda tipi oluşturma sonucu belirsiz. Tekrar POST gönderilmedi; 'Yeniden oluştur' ile kontrollü uzlaştırmayı çalıştırın veya doğru uzak kaydı elle eşleştirin.");
        }
    }

    private async Task<string> ReconcilePendingRoomAsync(ChannelRoomType type, ChannexInventory inventory, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(type.ExternalRoomTypeId)
            && inventory.RoomTypes.Any(r => r.Id == type.ExternalRoomTypeId))
            return type.ExternalRoomTypeId;
        var candidates = await OwnedRoomCandidatesAsync(type, inventory, ct);
        if (candidates.Count == 1)
        {
            type.ExternalRoomTypeId = candidates[0].Id;
            await db.SaveChangesAsync(ct);
            return candidates[0].Id;
        }
        var reason = string.IsNullOrWhiteSpace(type.RoomTypeCreateBaselineJson) || string.IsNullOrWhiteSpace(type.RoomTypeCreateSignature)
            ? "kanıt kaydı yok" : $"{candidates.Count} kesin aday";
        throw new ChannexStagingException($"{type.Title}: belirsiz oda tipi oluşturma sonucu otomatik uzlaştırılamadı ({reason}). Yeni kayıt gönderilmedi; adayları inceleyip doğru uzak kaydı elle eşleştirin.");
    }

    private async Task<string> CreateRatePlanAsync(ChannelRoomType type, ChannexInventory before,
        ChannexTestProperty property, string roomTypeId, string title, Room leader, CancellationToken ct, bool preserveBinding = false)
    {
        type.RatePlanCreatePending = true;
        type.RatePlanCreateBaselineJson = JsonSerializer.Serialize(before.RatePlans.Select(r => r.Id).ToArray());
        type.RatePlanCreateSignature = RateSignature(roomTypeId, title);
        await db.SaveChangesAsync(ct);
        var attributes = new Dictionary<string, object>
        {
            ["property_id"] = property.Id, ["room_type_id"] = roomTypeId, ["title"] = title,
            ["currency"] = "TRY", ["sell_mode"] = PerPerson, ["rate_mode"] = Manual,
            ["options"] = OptionPayload(leader, null)
        };
        // Karar 9: yeni plan henüz hiçbir OTA'ya bağlı değil; ayar Ceviz staging denemesinden sonra açılır.
        if (Options.SendMealType)
            attributes["meal_type"] = StandardMealType(ActiveMembers(type));
        try
        {
            var response = await client.SendAsync(Options.Environment, HttpMethod.Post, "rate_plans", Options.ApiKey,
                new { rate_plan = attributes }, ct);
            var createdId = ResponseId(response);
            if (!preserveBinding) type.ExternalRatePlanId = createdId;
            await db.SaveChangesAsync(ct);
            return createdId;
        }
        catch (ChannexStagingException ex) when (ex.IsKnownRejected)
        {
            ClearRatePending(type);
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
                var candidates = (await OwnedRateCandidatesAsync(type, after, ct)).Where(r => r.RoomTypeId == roomTypeId).ToList();
                if (candidates.Count == 1)
                {
                    if (!preserveBinding) type.ExternalRatePlanId = candidates[0].Id;
                    await db.SaveChangesAsync(ct);
                    return candidates[0].Id;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
            throw new ChannexStagingException($"{type.Title}: Channex fiyat planı oluşturma sonucu belirsiz. Tekrar POST gönderilmedi; 'Yeniden oluştur' ile kontrollü uzlaştırmayı çalıştırın veya doğru uzak kaydı elle eşleştirin.");
        }
    }

    private async Task<string> ReconcilePendingRatePlanAsync(ChannelRoomType type, ChannexInventory inventory,
        string roomTypeId, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(type.ExternalRatePlanId)
            && inventory.RatePlans.Any(r => r.Id == type.ExternalRatePlanId && r.RoomTypeId == roomTypeId))
            return type.ExternalRatePlanId;
        var candidates = (await OwnedRateCandidatesAsync(type, inventory, ct)).Where(r => r.RoomTypeId == roomTypeId).ToList();
        if (candidates.Count == 1)
        {
            type.ExternalRatePlanId = candidates[0].Id;
            await db.SaveChangesAsync(ct);
            return candidates[0].Id;
        }
        var reason = string.IsNullOrWhiteSpace(type.RatePlanCreateBaselineJson) || string.IsNullOrWhiteSpace(type.RatePlanCreateSignature)
            ? "kanıt kaydı yok" : $"{candidates.Count} kesin aday";
        throw new ChannexStagingException($"{type.Title}: belirsiz fiyat planı oluşturma sonucu otomatik uzlaştırılamadı ({reason}). Yeni kayıt gönderilmedi; adayları inceleyip doğru uzak kaydı elle eşleştirin.");
    }

    // A candidate is provably created by our own POST only if it is absent from the durable pre-POST
    // baseline, matches the signature of what we sent, and is not claimed by another local type. Without
    // that durable evidence (e.g. legacy pending rows) nothing is auto-adopted.
    private async Task<List<ChannexTestRoomType>> OwnedRoomCandidatesAsync(ChannelRoomType type, ChannexInventory inventory, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(type.RoomTypeCreateBaselineJson) || string.IsNullOrWhiteSpace(type.RoomTypeCreateSignature))
            return [];
        var baseline = (JsonSerializer.Deserialize<string[]>(type.RoomTypeCreateBaselineJson) ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var claimed = await OtherClaimedRoomIdsAsync(type, ct);
        return inventory.RoomTypes.Where(r => !baseline.Contains(r.Id) && !claimed.Contains(r.Id)
            && RoomSignatureMatches(r, type.RoomTypeCreateSignature)).ToList();
    }

    private async Task<List<ChannexTestRatePlan>> OwnedRateCandidatesAsync(ChannelRoomType type, ChannexInventory inventory, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(type.RatePlanCreateBaselineJson) || string.IsNullOrWhiteSpace(type.RatePlanCreateSignature))
            return [];
        var baseline = (JsonSerializer.Deserialize<string[]>(type.RatePlanCreateBaselineJson) ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var claimed = await OtherClaimedRateIdsAsync(type, ct);
        return inventory.RatePlans.Where(r => !baseline.Contains(r.Id) && !claimed.Contains(r.Id)
            && RateSignatureMatches(r, type.RatePlanCreateSignature)).ToList();
    }

    private async Task<HashSet<string>> OtherClaimedRoomIdsAsync(ChannelRoomType type, CancellationToken ct) =>
        (await db.ChannelRoomTypes.AsNoTracking()
            .Where(t => t.ChannelPropertyMappingId == type.ChannelPropertyMappingId && t.Id != type.Id && t.ExternalRoomTypeId != null)
            .Select(t => t.ExternalRoomTypeId!).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);

    // Satılan IVA planlarının uzak kimlikleri de sahiplenilmiş sayılır; Standart uzlaştırması onları asla benimsemez.
    private async Task<HashSet<string>> OtherClaimedRateIdsAsync(ChannelRoomType type, CancellationToken ct) =>
        (await db.ChannelRoomTypes.AsNoTracking()
            .Where(t => t.ChannelPropertyMappingId == type.ChannelPropertyMappingId && t.Id != type.Id && t.ExternalRatePlanId != null)
            .Select(t => t.ExternalRatePlanId!).ToListAsync(ct))
        .Concat(await db.ChannelRoomTypeRatePlans.AsNoTracking()
            .Where(m => m.ChannelRoomType.ChannelPropertyMappingId == type.ChannelPropertyMappingId && m.ExternalRatePlanId != null)
            .Select(m => m.ExternalRatePlanId!).ToListAsync(ct))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private const char SignatureSeparator = '';
    private static string RoomSignature(string title, int count, int adults) =>
        string.Join(SignatureSeparator, title, count.ToString(CultureInfo.InvariantCulture), adults.ToString(CultureInfo.InvariantCulture));
    private static string RateSignature(string roomTypeId, string title) => string.Join(SignatureSeparator, roomTypeId, title);
    private static bool RoomSignatureMatches(ChannexTestRoomType room, string signature)
    {
        var parts = signature.Split(SignatureSeparator);
        return parts.Length == 3 && room.RoomKind == "room" && room.Title == parts[0]
            && room.CountOfRooms.ToString(CultureInfo.InvariantCulture) == parts[1]
            && room.Adults.ToString(CultureInfo.InvariantCulture) == parts[2];
    }
    private static bool RateSignatureMatches(ChannexTestRatePlan plan, string signature)
    {
        var parts = signature.Split(SignatureSeparator);
        // Creates are per_person now; a per_room candidate can only stem from a create made before the switch.
        return parts.Length == 2 && plan.RoomTypeId == parts[0] && plan.Title == parts[1]
            && plan.Currency == "TRY" && IsIvaSellMode(plan.SellMode) && plan.RateMode == Manual;
    }

    private const string PerRoom = "per_room";
    private const string PerPerson = "per_person";
    private const string Manual = "manual";

    public static bool IsLegacyMigrationPending(ChannelRoomType type) =>
        type.RatePlanCreatePending && type.RatePlanCreateSignature?.EndsWith(
            $"{SignatureSeparator}IVA STANDARD {type.Code} OBP", StringComparison.Ordinal) == true;

    // IVA only ever owns manual plans; per_room is the legacy shape, per_person the target (Booking.com OBP).
    private static bool IsIvaSellMode(string sellMode) => sellMode is PerRoom or PerPerson;

    private static bool HasOccupancyOptions(ChannexTestRatePlan plan, Room leader) =>
        plan.SellMode == PerPerson
        && (plan.Options ?? []).Select(o => o.Occupancy).OrderBy(o => o).SequenceEqual(Enumerable.Range(1, leader.Capacity));

    private static bool IsTargetPlan(ChannexTestRatePlan plan, Room leader) =>
        plan.RateMode == Manual && HasOccupancyOptions(plan, leader)
        && plan.Options!.Where(o => o.IsPrimary).Select(o => o.Occupancy).SequenceEqual(new[] { ChannexAri.PrimaryOccupancy(leader) });

    // Rate plan write body per the documented create/update contract (update takes the same fields as create).
    private static Dictionary<string, object> PlanAttributes(ChannexTestProperty property, string roomTypeId, string title, string sellMode) =>
        new() { ["property_id"] = property.Id, ["room_type_id"] = roomTypeId, ["title"] = title, ["currency"] = "TRY",
            ["sell_mode"] = sellMode, ["rate_mode"] = Manual };

    // One option per adult count 1..Capacity; the room type's default occupancy is primary. An existing option keeps
    // its id (and its stored default rate) so Channex updates it in place; a new option gets the create-time rate 0.
    private static object[] OptionPayload(Room leader, IReadOnlyList<ChannexRateOption>? existing)
    {
        var primary = ChannexAri.PrimaryOccupancy(leader);
        return Enumerable.Range(1, leader.Capacity).Select(occupancy =>
        {
            var option = new Dictionary<string, object> { ["occupancy"] = occupancy, ["is_primary"] = occupancy == primary };
            if (existing?.FirstOrDefault(o => o.Occupancy == occupancy)?.Id is { } id) option["id"] = id;
            else option["rate"] = 0;
            return (object)option;
        }).ToArray();
    }

    private static string Shape(string? sellMode, IReadOnlyList<ChannexRateOption>? options)
    {
        var list = options ?? [];
        var occupancies = list.Count == 0 ? "yok" : string.Join(",", list.Select(o => o.Occupancy).OrderBy(o => o));
        var primary = list.Where(o => o.IsPrimary).Select(o => o.Occupancy).ToList();
        return $"{(string.IsNullOrEmpty(sellMode) ? "?" : sellMode)}, kişi seçenekleri {occupancies}, primary {(primary.Count == 0 ? "yok" : string.Join(",", primary))}";
    }

    // What Channex reported in its answer to our write (PUT returns the saved plan): support evidence only, the
    // read-back decides.
    private static string? ResponseShape(JsonElement response) =>
        response.ValueKind == JsonValueKind.Object && response.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
        && data.TryGetProperty("attributes", out var attributes) && attributes.ValueKind == JsonValueKind.Object
            ? Shape(attributes.TryGetProperty("sell_mode", out var mode) && mode.ValueKind == JsonValueKind.String ? mode.GetString() : null,
                ChannexStagingClient.ReadRateOptions(attributes))
            : null;

    /// <summary>
    /// Channex did not keep all occupancy options. sell_mode is immutable, so do not attempt a per_room rollback.
    /// Record the evidence and hold prices; the open issue prevents repeated option writes until review.
    /// </summary>
    private async Task<string> RecordIncompletePersonPlanAsync(int connectionId,
        ChannelRoomType type, Room leader, ChannexTestRatePlan plan, string? writeShape, CancellationToken ct)
    {
        var message = $"{type.Title}: Channex kişi başı fiyat seçeneklerini tutmadı. Gönderilen: per_person, kişi seçenekleri 1-{leader.Capacity}, " +
            $"primary {ChannexAri.PrimaryOccupancy(leader)}; yazma yanıtı: {writeShape ?? "-"}; geri okunan: {Shape(plan.SellMode, plan.Options)}.";
        message += $" Sell mode değiştirilemez; plan per_person olarak bırakıldı. Fiyatlar bekletiliyor. " +
            $"'{ObpConversionIssue}' uyarısını inceleyip çözdükten sonra seçenekleri aynı modda yeniden gönderebilirsiniz.";
        var open = await db.ChannelSyncIssues.FirstOrDefaultAsync(i => i.ChannelConnectionId == connectionId && i.IssueType == ObpConversionIssue
            && i.ExternalReference == plan.Id && !i.IsResolved, ct);
        if (open != null) open.Message = Cut(message, 2000);
        else db.ChannelSyncIssues.Add(new ChannelSyncIssue { ChannelConnectionId = connectionId, IssueType = ObpConversionIssue,
            ExternalReference = plan.Id, Severity = ChannelSyncIssueSeverity.Error, Message = Cut(message, 2000) });
        return message;
    }

    private async Task ResolveObpConversionIssueAsync(int connectionId, string ratePlanId, CancellationToken ct)
    {
        foreach (var issue in await db.ChannelSyncIssues.Where(i => i.ChannelConnectionId == connectionId && i.IssueType == ObpConversionIssue
                     && i.ExternalReference == ratePlanId && !i.IsResolved).ToListAsync(ct))
        {
            issue.IsResolved = true;
            issue.ResolvedAt = DateTime.UtcNow;
        }
    }
    private static void ClearRoomPending(ChannelRoomType type)
    { type.RoomTypeCreatePending = false; type.RoomTypeCreateBaselineJson = null; type.RoomTypeCreateSignature = null; }
    private static void ClearRatePending(ChannelRoomType type)
    { type.RatePlanCreatePending = false; type.RatePlanCreateBaselineJson = null; type.RatePlanCreateSignature = null; }

    private static bool NormalizeLegacyAutomaticTitle(ChannelRoomType type, IReadOnlyList<Room> members)
    {
        if (members.Count != 1 || type.Title != $"{members[0].RoomCode} - {members[0].Name}") return false;
        type.Title = Cut(members[0].Name, 200);
        return true;
    }

    private async Task<string> UniqueRoomTypeCodeAsync(int propertyMappingId, string baseCode, CancellationToken ct)
    {
        if (baseCode.Length > 90) baseCode = baseCode[..90];
        var code = baseCode;
        for (var i = 2; await db.ChannelRoomTypes.AnyAsync(t => t.ChannelPropertyMappingId == propertyMappingId && t.Code == code, ct); i++)
            code = $"{baseCode}-{i}";
        return code;
    }
    private static string ResponseId(JsonElement response) => Guid.Parse(response.GetProperty("data").GetProperty("id").GetString()!).ToString("D");
    private static string Cut(string value, int max) => value.Length <= max ? value : value[..max];
}
