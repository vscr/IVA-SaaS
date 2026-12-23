using System.Security.Claims;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Web.Services;

/// <summary>Reddedilen gönderimin sayfaya taşıdığı değerler (yalnız ilgili bölüm dolu).</summary>
public sealed class PricesPageState
{
    public List<NightlyPriceInput>? PostedNightly { get; init; }
    public IReadOnlyList<NightlyPriceError> NightlyErrors { get; init; } = [];
    public SeasonFormState? Season { get; init; }
    public List<BulkCalendarRowDto>? RestrictionRows { get; init; }
    public IReadOnlyList<string> RestrictionErrors { get; init; } = [];
    public int? PlanFormId { get; init; }
    public RatePlanDto? PostedPlan { get; init; }
    public RatePlanValidation.Error? PlanError { get; init; }
    public string? PlanDirection { get; init; }
    public PriceCheckRequest? Check { get; init; }
}

/// <summary>
/// Fiyatlar sayfasının modeli (23.11.2026). Sayfa ve sayfaya dönen bütün POST uçları (PricesController, RatePlanController,
/// RoomManagementController) aynı modeli kurar. Hesap yazmaz; yalnız okur: aktif odalar (PricingTargets), oda tipleri, sezon
/// kayıtları, kalış kuralları, seçenekler ve "Fiyatı dene" sonucu (PriceCheckService → misafirin QuoteAsync yolu).
/// Gecelik fiyat bölümü rooms.view, sezon/seçenek/dene bölümleri pricing.view ister; düzenleme .edit izinleriyle.
/// </summary>
public sealed class PricesPageBuilder(
    IRoomService rooms,
    IRoomTypeService roomTypes,
    IRoomPricingService pricings,
    IStayRuleService stayRules,
    IRatePlanService ratePlans,
    PriceCheckService priceCheck,
    IPermissionService permissions,
    ApplicationDbContext db)
{
    public const string ViewPath = "~/Views/Admin/Prices/Index.cshtml";

    public async Task<PricesPageViewModel> BuildAsync(ClaimsPrincipal user, PricesPageState? state = null)
    {
        state ??= new PricesPageState();
        var isAdmin = user.IsInRole("Admin");
        async Task<bool> Can(string key) => isAdmin || (user.IsInRole("Manager") && await permissions.HasPermissionAsync("Manager", key));
        var canViewRooms = await Can("rooms.view");
        var canViewPricing = await Can("pricing.view");

        var active = (await rooms.GetAllActiveRoomsAsync()).ToList();
        var targets = PricingTargets.Build(active);

        var nightly = canViewRooms ? await NightlyAsync(active, state.PostedNightly) : [];

        List<SeasonCard> seasons = [];
        List<StayRestrictionListDto> rules = [];
        List<StayDayClosureListDto> closures = [];
        RatePlanPageViewModel? options = null;
        List<ActiveRatePlan> activePlans = [];
        PriceCheckResult? check = null;
        if (canViewPricing)
        {
            seasons = Cards(PricingTargets.Seasons(targets, await pricings.GetAllPricingsAsync()));
            rules = await stayRules.ListUpcomingAsync();
            closures = await stayRules.ListUpcomingClosuresAsync();
            options = await OptionsAsync(active, targets, state.PlanFormId, state.PostedPlan, state.PlanError, state.PlanDirection);
            activePlans = await ratePlans.GetActiveAsync();
            if (state.Check != null) check = await priceCheck.CheckAsync(state.Check, targets, activePlans);
        }

        return new PricesPageViewModel
        {
            CanViewRooms = canViewRooms,
            CanEditRooms = await Can("rooms.edit"),
            CanViewPricing = canViewPricing,
            CanEditPricing = await Can("pricing.edit"),
            Nightly = nightly,
            NightlyErrors = state.NightlyErrors,
            Targets = targets,
            Seasons = seasons,
            PostedSeason = state.Season,
            RestrictionRows = state.RestrictionRows ?? [],
            RestrictionErrors = state.RestrictionErrors,
            StayRules = rules,
            DayClosures = closures,
            Options = options,
            ActivePlans = activePlans,
            CheckRequest = state.Check,
            Check = check
        };
    }

    // Tipler misafir sitesindeki sırayla (bütün tipler; odası olmayan tip de fiyatlanabilir), sonra tipsiz aktif odalar oda koduna göre.
    // Reddedilen gönderimde satırın değerleri girilenlerdir (aynı sırada çizilmişti).
    private async Task<List<NightlyRow>> NightlyAsync(List<RoomListDto> active, List<NightlyPriceInput>? posted)
    {
        var rows = new List<NightlyRow>();
        foreach (var type in await roomTypes.GetOptionsAsync())
        {
            var typeRooms = active.Where(r => r.RoomTypeId == type.Id).OrderBy(r => r.RoomCode, StringComparer.OrdinalIgnoreCase).ToList();
            rows.Add(new NightlyRow(type.Id, null, type.Name, null, typeRooms.Select(r => r.Name).ToList(), type.Capacity,
                type.BasePrice, type.BaseGuestCount, type.ExtraGuestPrice, type.PriceIncludesBreakfast));
        }
        foreach (var room in active.Where(r => r.RoomTypeId == null).OrderBy(r => r.RoomCode, StringComparer.OrdinalIgnoreCase))
            rows.Add(new NightlyRow(null, room.Id, room.Name, room.RoomCode, [room.Name], room.Capacity, room.BasePrice, room.BaseGuestCount,
                room.ExtraGuestPrice, room.PriceIncludesBreakfast));
        if (posted == null) return rows;
        return rows.Select(row =>
        {
            var input = posted.FirstOrDefault(p => row.IsType ? p.TypeId == row.TypeId : p.RoomId == row.RoomId);
            return input == null ? row : row with
            {
                BasePrice = input.BasePrice, BaseGuestCount = input.BaseGuestCount, ExtraGuestPrice = input.ExtraGuestPrice,
                PriceIncludesBreakfast = input.PriceIncludesBreakfast
            };
        }).ToList();
    }

    /// <summary>Tip bazlı sezon satırlarını (PricingTargets.Seasons) ad + tarih aralığıyla karta toplar; kartlar başlangıca göre.</summary>
    public static List<SeasonCard> Cards(IEnumerable<SeasonGroup> groups) =>
        groups.GroupBy(g => (Name: g.SeasonName ?? "", g.StartDate, g.EndDate))
            .Select(g => new SeasonCard(g.Key.Name.Length == 0 ? null : g.Key.Name, g.Key.StartDate, g.Key.EndDate, g.ToList()))
            .OrderBy(c => c.StartDate).ThenBy(c => c.EndDate).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    // Seçenekler: RatePlanController'ın kurduğu modelin aynısı. Örnek tutar ilk oda tipinin (yoksa ilk tipsiz odanın) gecelik
    // fiyatıyla; seçenek o odada gösterilmiyorsa (BoardTypes.HiddenForRoom) sıradaki tip denenir.
    private async Task<RatePlanPageViewModel> OptionsAsync(List<RoomListDto> active, List<PricingTarget> targets,
        int? postedId, RatePlanDto? posted, RatePlanValidation.Error? error, string? direction)
    {
        var plans = await ratePlans.GetAllAsync();
        var newTranslations = await ratePlans.EmptyTranslationsAsync();
        if (posted != null) posted.Translations = MergeTranslations(posted.Translations,
            postedId == 0 ? newTranslations : plans.FirstOrDefault(p => p.Id == postedId)?.Translations ?? newTranslations);

        bool? standardBreakfast = active.Count == 0 ? null
            : active.All(r => r.PriceIncludesBreakfast) ? true
            : active.All(r => !r.PriceIncludesBreakfast) ? false : null;
        var samples = targets
            .Select(t => (t.Name, Room: active.First(r => r.Id == t.RoomIds[0])))
            .Where(x => x.Room.BasePrice > 0)
            .ToList();
        var examples = new Dictionary<int, string>();
        foreach (var plan in plans)
        {
            var sample = samples.FirstOrDefault(x =>
                !BoardTypes.HiddenForRoom(plan.BoardType, plan.AdjustmentPercent, plan.NonRefundable, x.Room.PriceIncludesBreakfast));
            if (sample.Room != null && RatePlanSummary.NightlyExample(sample.Name, sample.Room.BasePrice, plan.AdjustmentPercent) is { } text)
                examples[plan.Id] = text;
        }

        var channelRoomTypes = await db.ChannelRoomTypes.AsNoTracking().CountAsync(t => t.IsActive && t.ExternalRoomTypeId != null);
        return new RatePlanPageViewModel
        {
            Plans = plans,
            NewTranslations = newTranslations,
            StandardIncludesBreakfast = standardBreakfast,
            Examples = examples,
            ExampleName = samples.Count > 0 ? samples[0].Name : null,
            ExamplePrice = samples.Count > 0 ? samples[0].Room.BasePrice : 0,
            ChannelRoomTypes = channelRoomTypes,
            PostedId = postedId,
            Posted = posted,
            PostedDirection = direction,
            Error = error
        };
    }

    // Gönderilen çeviriler dil adını taşımaz; dil listesi kayıtlı olandan, değerler gönderilenden alınır.
    private static List<RatePlanTranslationInput> MergeTranslations(List<RatePlanTranslationInput>? posted, List<RatePlanTranslationInput> languages) =>
        languages.Select(l =>
        {
            var p = posted?.FirstOrDefault(x => string.Equals(x.LangCode, l.LangCode, StringComparison.OrdinalIgnoreCase));
            return new RatePlanTranslationInput { LangCode = l.LangCode, LangName = l.LangName, Name = p?.Name, IncludesNote = p?.IncludesNote };
        }).ToList();
}
