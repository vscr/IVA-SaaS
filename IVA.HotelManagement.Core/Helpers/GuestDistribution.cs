namespace IVA.HotelManagement.Core.Helpers;

/// <summary>Dağıtıma giren oda (sıra önemlidir: misafirin seçtiği sırayla).</summary>
public sealed record DistributionRoom(int RoomId, int Capacity, int BaseGuestCount, int MaxChildren);

/// <summary>Bir odaya düşen yetişkin ve çocuk sayısı (çocuk: ChildPolicy yaş bandında).</summary>
public sealed record RoomOccupancy(int RoomId, int GuestCount, int ChildCount);

/// <summary>
/// 26.09.2026: Çoklu oda kişi dağıtımının TEK tanımı. Önceden aynı algoritma kombinasyon
/// önerisinde (RoomCombinationPlanner) ve kayıtta (ReservationController) ayrı ayrı yazılıydı ve
/// kayıt tarafı kalan kişiyi hiç kontrol etmiyordu: kapasitesi toplam 6 olan odalara 8 kişi
/// gönderildiğinde 2 kişi sessizce düşüyor, rezervasyon 6 kişiyle oluşuyordu.
/// Kural (mevcut işletme kuralı — panel ve takvim de her kayıtta en az 1 kişi ister):
///   1) her odaya en az 1 yetişkin,
///   2) sonra her odanın standart kişi sayısına kadar,
///   3) kalanlar oda kapasitesine kadar (seçim sırasıyla).
/// Ücretsiz çocuklar odaların çocuk limitine sırayla dağıtılır.
/// Dağıtım yapılamıyorsa (yetişkin oda sayısından az, kapasite ya da çocuk limiti yetmiyor) null döner.
/// </summary>
public static class GuestDistribution
{
    public static IReadOnlyList<RoomOccupancy>? Distribute(IReadOnlyList<DistributionRoom> rooms, int adults, int children)
    {
        if (rooms.Count == 0 || adults < rooms.Count || children < 0)
            return null;
        if (rooms.Sum(r => r.Capacity) < adults || rooms.Sum(r => Math.Max(0, r.MaxChildren)) < children)
            return null;
        if (rooms.Any(r => r.Capacity < 1))
            return null;

        var guests = new int[rooms.Count];
        var remaining = adults;

        for (var i = 0; i < rooms.Count; i++)
        {
            guests[i] = 1;
            remaining--;
        }
        for (var i = 0; i < rooms.Count && remaining > 0; i++)
        {
            var take = Math.Min(Math.Max(0, Math.Min(rooms[i].BaseGuestCount, rooms[i].Capacity) - guests[i]), remaining);
            guests[i] += take;
            remaining -= take;
        }
        for (var i = 0; i < rooms.Count && remaining > 0; i++)
        {
            var take = Math.Min(rooms[i].Capacity - guests[i], remaining);
            guests[i] += take;
            remaining -= take;
        }
        if (remaining != 0) return null;

        var kids = new int[rooms.Count];
        var remainingKids = children;
        for (var i = 0; i < rooms.Count && remainingKids > 0; i++)
        {
            var take = Math.Min(Math.Max(0, rooms[i].MaxChildren), remainingKids);
            kids[i] = take;
            remainingKids -= take;
        }
        if (remainingKids != 0) return null;

        return rooms.Select((r, i) => new RoomOccupancy(r.RoomId, guests[i], kids[i])).ToList();
    }
}
