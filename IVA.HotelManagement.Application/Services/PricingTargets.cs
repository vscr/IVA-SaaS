using System.Globalization;
using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Application.Services;

/// <summary>
/// Sezon ve takvim sayfasının seçim birimi (22.11.2026, fiyat sadeleştirme 2. aşama): oda tipi (tipin bütün aktif odaları)
/// ya da tipi olmayan tek oda. Form tipi <c>rows[i].RoomTypeIds</c>, tipsiz odayı <c>rows[i].RoomIds</c> ile gönderir;
/// sunucu tipi kayıt anındaki odalarına açar (RoomCalendarBulkService). <see cref="Key"/> listede filtre anahtarıdır.
/// </summary>
public sealed record PricingTarget(int? TypeId, int? RoomId, string Name, string? Code, IReadOnlyList<int> RoomIds,
    IReadOnlyList<string> RoomNames, decimal BasePrice)
{
    public bool IsType => TypeId != null;
    public string Key => IsType ? "t" + TypeId!.Value.ToString(CultureInfo.InvariantCulture) : "r" + RoomId!.Value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Kayıtlı sezonların tip bazında görünümü: aynı tipteki odaların aynı sezonu (başlangıç, bitiş, fiyat, ad) tek satırdır.
/// Sezon tipin her odasında yoksa <see cref="MissingRoomNames"/> doludur ("odalarda farklı"). <see cref="PricingIds"/>
/// satırın bütün kayıtlarıdır: silme ve forma aktarma tip bazında çalışır.
/// </summary>
public sealed record SeasonGroup(PricingTarget Target, DateTime StartDate, DateTime EndDate, decimal Price, string? SeasonName,
    IReadOnlyList<int> PricingIds, IReadOnlyList<string> RoomNames, IReadOnlyList<string> MissingRoomNames)
{
    public bool Differs => MissingRoomNames.Count > 0;
}

public static class PricingTargets
{
    /// <summary>Tipler misafir sitesindeki sırayla, sonra tipsiz odalar oda koduna göre. Yalnız aktif odalar.</summary>
    public static List<PricingTarget> Build(IEnumerable<RoomListDto> activeRooms)
    {
        var rooms = activeRooms.OrderBy(r => r.RoomCode, StringComparer.OrdinalIgnoreCase).ToList();
        var types = rooms.Where(r => r.RoomTypeId != null)
            .GroupBy(r => r.RoomTypeId!.Value)
            .OrderBy(g => g.First().RoomTypeSortOrder).ThenBy(g => g.First().RoomTypeName, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => new PricingTarget(g.Key, null, g.First().RoomTypeName ?? "", null, g.Select(r => r.Id).ToList(),
                g.Select(r => r.Name).ToList(), g.First().BasePrice));
        var free = rooms.Where(r => r.RoomTypeId == null)
            .Select(r => new PricingTarget(null, r.Id, r.Name, r.RoomCode, [r.Id], [r.Name], r.BasePrice));
        return types.Concat(free).ToList();
    }

    /// <summary>Kayıtlı sezonları hedeflere göre gruplar; hedef sırası, sonra başlangıç tarihi.</summary>
    public static List<SeasonGroup> Seasons(IReadOnlyList<PricingTarget> targets, IEnumerable<RoomPricingListDto> pricings)
    {
        var byRoom = pricings.ToDictionary(p => p.RoomId, p => p.Pricings);
        var groups = new List<SeasonGroup>();
        foreach (var target in targets)
        {
            var rows = target.RoomIds
                .SelectMany(roomId => byRoom.GetValueOrDefault(roomId, []).Select(p => (Room: roomId, Pricing: p)))
                .GroupBy(x => (Start: x.Pricing.StartDate.Date, End: x.Pricing.EndDate.Date, x.Pricing.Price,
                    Name: string.IsNullOrWhiteSpace(x.Pricing.SeasonName) ? null : x.Pricing.SeasonName.Trim()))
                .OrderBy(g => g.Key.Start).ThenBy(g => g.Key.End).ThenBy(g => g.Key.Price);
            foreach (var g in rows)
            {
                var present = g.Select(x => x.Room).ToHashSet();
                string NameOf(int index) => target.RoomNames[index];
                var indexes = Enumerable.Range(0, target.RoomIds.Count).ToList();
                groups.Add(new SeasonGroup(target, g.Key.Start, g.Key.End, g.Key.Price, g.Key.Name,
                    g.Select(x => x.Pricing.Id!.Value).ToList(),
                    indexes.Where(i => present.Contains(target.RoomIds[i])).Select(NameOf).ToList(),
                    indexes.Where(i => !present.Contains(target.RoomIds[i])).Select(NameOf).ToList()));
            }
        }
        return groups;
    }
}
