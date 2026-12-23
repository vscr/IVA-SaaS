using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>Misafir ve acente aynı etkin plan sırasını ve oda bazlı görünürlük kuralını kullanır.</summary>
public static class RatePlanOffers
{
    public static IOrderedQueryable<RatePlan> OrderedActive(IQueryable<RatePlan> plans) =>
        plans.Where(p => p.IsActive).OrderBy(p => p.SortOrder).ThenBy(p => p.Id);

    public static IEnumerable<ActiveRatePlan> ForRooms(IEnumerable<ActiveRatePlan> plans,
        IEnumerable<bool> roomBreakfast, bool refundableOnly = false)
    {
        var breakfasts = roomBreakfast.ToArray();
        return plans.Where(p => (!refundableOnly || !p.NonRefundable)
            && !breakfasts.Any(b => BoardTypes.HiddenForRoom(p.Board, p.AdjustmentPercent, p.NonRefundable, b)));
    }

    public sealed record Option(ActiveRatePlan? Plan, BoardType Board);

    // Standard is always first; the remaining options retain the shared active-plan order.
    public static IEnumerable<Option> Options(IEnumerable<ActiveRatePlan> plans, bool breakfast, bool refundableOnly = false)
    {
        yield return new(null, BoardTypes.Standard(breakfast));
        foreach (var plan in ForRooms(plans, [breakfast], refundableOnly))
            yield return new(plan, BoardTypes.Effective(plan.Board, breakfast));
    }

    public static IEnumerable<BoardType> OfferedBoards(IEnumerable<ActiveRatePlan> plans, bool breakfast) =>
        Options(plans, breakfast).Select(o => o.Board);
}
