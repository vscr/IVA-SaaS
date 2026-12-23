using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;

namespace IVA.HotelManagement.Web.Helpers;

public static class RoomGrouping
{
    public static IReadOnlyList<IReadOnlyList<T>> Group<T, TOffer>(
        IEnumerable<T> rooms, Func<T, RoomListDto> getRoom, Func<T, TOffer> getOffer)
    {
        return rooms.GroupBy(item =>
        {
            var room = getRoom(item);
            return (
                room.RoomTypeId,
                UntypedRoomId: room.RoomTypeId.HasValue ? (int?)null : room.Id,
                View: Clean(room.ViewDescription),
                Bed: Clean(room.BedLayout),
                Area: room.AreaSqm is > 0 ? room.AreaSqm : null,
                room.Capacity,
                room.MaxChildren,
                room.BaseGuestCount,
                room.ExtraGuestPrice,
                room.PriceIncludesBreakfast,
                Offer: getOffer(item));
        })
        .SelectMany(group => GroupByAmenities(group, getRoom))
        .ToList();
    }

    private static IEnumerable<IReadOnlyList<T>> GroupByAmenities<T>(IEnumerable<T> candidates, Func<T, RoomListDto> getRoom)
    {
        var groups = new List<((string Icon, string Name)[] Amenities, List<T> Rooms)>();
        foreach (var candidate in candidates)
        {
            var amenities = Amenities(getRoom(candidate)).Select(a => (a.IconClass, a.Name)).ToArray();
            var match = groups.FindIndex(group => group.Amenities.SequenceEqual(amenities));
            if (match >= 0)
                groups[match].Rooms.Add(candidate);
            else
                groups.Add((amenities, [candidate]));
        }
        return groups.Select(group => (IReadOnlyList<T>)group.Rooms);
    }

    public static IEnumerable<RoomAmenityDto> Amenities(RoomListDto room) =>
        room.Amenities.Where(a => !string.IsNullOrWhiteSpace(a.Name)).OrderBy(a => a.SortOrder);

    public static string DisplayName(RoomListDto room, int count) =>
        count > 1 && !string.IsNullOrWhiteSpace(room.RoomTypeName) ? room.RoomTypeName : room.Name;

    public static string CountTemplate(ITranslator translator, LodgingLabels lodging)
    {
        var template = lodging.Label("wizard.result_count", translator["wizard.result_count"]);
        return translator.Lang == "en" && template == "{0} room(s)" ? "{0} rooms" : template;
    }

    public static string CapacityLabel(ITranslator translator, RoomListDto room)
    {
        var adults = translator[room.Capacity == 1 ? "wizard.adult" : "wizard.adults"];
        if (room.MaxChildren == 0) return $"{room.Capacity} {adults}";
        var children = translator[room.MaxChildren == 1 ? "wizard.child" : "wizard.children_short"];
        return $"{room.Capacity} {adults} + {room.MaxChildren} {children}";
    }

    public static string Facts(RoomListDto room) =>
        string.Join(" · ", new[] { Clean(room.ViewDescription), Clean(room.BedLayout), room.AreaSqm is > 0 ? $"{room.AreaSqm} m²" : null }
            .Where(part => part != null));

    public static RoomImageDto? Cover(RoomListDto room) => room.Images?
        .Where(image => !image.IsVideo)
        .OrderByDescending(image => image.IsCover)
        .ThenBy(image => image.DisplayOrder)
        .FirstOrDefault(image => !string.IsNullOrWhiteSpace(image.FilePath));

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
