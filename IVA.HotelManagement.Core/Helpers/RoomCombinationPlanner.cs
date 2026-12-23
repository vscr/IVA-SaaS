namespace IVA.HotelManagement.Core.Helpers;

/// <summary>Kombinasyon aramasına giren müsait oda (fiyat içermez — arama saf hesaptır).</summary>
public sealed record CombinationRoom(int Id, int Capacity, int BaseGuestCount, int MaxChildren);

/// <summary>Kombinasyondaki bir odaya düşen misafir sayısı.</summary>
public sealed record CombinationPlanRoom(int RoomId, int GuestCount);

/// <summary>Bir oda kombinasyonu önerisi.</summary>
public sealed record CombinationPlan(IReadOnlyList<CombinationPlanRoom> Rooms, int TotalCapacity);

/// <summary>
/// Tek odaya sığmayan grup için oda kombinasyonu üretir.
/// </summary>
/// <remarks>
/// 24.09.2026: Bu mantık <c>ReservationController.CheckMultiRoom</c> içinde gömülüydü ve
/// sınırsızdı. 14 odalı gerçek veriyle ölçüldüğünde 12 kişilik tek bir herkese açık istek
/// ~26 saniye sürüyor, ~2 MB yanıt ve ~100.000 SQL çalıştırması üretiyordu (fiyat sorguları
/// özyinelemenin içindeydi). Buraya taşınmasının üç sebebi var:
///   • arama saf hesap oldu — veritabanına hiç dokunmuyor,
///   • derinlik ve aday sayısı üst sınırlarla bağlandı,
///   • birim testle davranışı sabitlenebilir hale geldi.
///
/// Üretilen kombinasyonlar <b>minimaldir</b>: içinden herhangi bir oda çıkarıldığında talebi
/// karşılamaya devam eden kombinasyon önerilmez (orijinal davranış korundu).
/// </remarks>
public static class RoomCombinationPlanner
{
    /// <summary>Bir kombinasyondaki en fazla oda sayısı.</summary>
    public const int DefaultMaxRoomsPerCombination = 6;

    /// <summary>Arama sırasında toplanacak en fazla aday. Bulununca arama durur.</summary>
    public const int DefaultMaxCandidates = 200;

    public static IReadOnlyList<CombinationPlan> Plan(
        IReadOnlyList<CombinationRoom> availableRooms,
        int guestCount,
        int childCount,
        int maxRoomsPerCombination = DefaultMaxRoomsPerCombination,
        int maxCandidates = DefaultMaxCandidates)
    {
        var results = new List<CombinationPlan>();
        if (availableRooms.Count == 0 || guestCount <= 0) return results;
        if (maxRoomsPerCombination < 2 || maxCandidates <= 0) return results;

        var indices = new List<int>();
        Search(0);
        return results;

        void Search(int start)
        {
            if (results.Count >= maxCandidates) return;

            if (indices.Count >= 2 && IsSufficient(indices))
            {
                // Talebi karşılayan ilk (en küçük) küme bulundu; daha fazla oda eklemek
                // gereksiz olurdu, bu dal burada biter.
                if (IsMinimal(indices) && BuildPlan(indices) is { } plan) results.Add(plan);
                return;
            }

            if (indices.Count >= maxRoomsPerCombination) return;

            for (var i = start; i < availableRooms.Count; i++)
            {
                if (results.Count >= maxCandidates) return;

                indices.Add(i);
                Search(i + 1);
                indices.RemoveAt(indices.Count - 1);
            }
        }

        bool IsSufficient(List<int> selection)
        {
            var capacity = 0;
            var children = 0;
            foreach (var index in selection)
            {
                capacity += availableRooms[index].Capacity;
                children += availableRooms[index].MaxChildren;
            }
            return capacity >= guestCount && children >= childCount;
        }

        // Bir oda çıkarıldığında hâlâ yetiyorsa bu kombinasyon gereğinden büyüktür.
        bool IsMinimal(List<int> selection)
        {
            for (var skip = 0; skip < selection.Count; skip++)
            {
                var capacity = 0;
                var children = 0;
                for (var i = 0; i < selection.Count; i++)
                {
                    if (i == skip) continue;
                    capacity += availableRooms[selection[i]].Capacity;
                    children += availableRooms[selection[i]].MaxChildren;
                }
                if (capacity >= guestCount && children >= childCount) return false;
            }
            return true;
        }

        // 26.09.2026: Dağıtım kayıtla AYNI kuraldan (GuestDistribution): her odaya en az 1 yetişkin.
        // Önceden bir oda yalnız çocuk limiti için kombinasyona girdiğinde 0 yetişkinli oda önerilebiliyordu.
        CombinationPlan? BuildPlan(List<int> selection)
        {
            var rooms = selection.Select(i => availableRooms[i]).ToList();
            var occupancy = GuestDistribution.Distribute(
                rooms.Select(r => new DistributionRoom(r.Id, r.Capacity, r.BaseGuestCount, r.MaxChildren)).ToList(),
                guestCount, childCount);
            if (occupancy == null) return null;

            return new CombinationPlan(
                occupancy.Select(o => new CombinationPlanRoom(o.RoomId, o.GuestCount)).ToList(),
                rooms.Sum(r => r.Capacity));
        }
    }
}
