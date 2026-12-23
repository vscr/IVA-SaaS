using IVA.HotelManagement.Core.Helpers;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Kombinasyon araması herkese açık uç noktanın (SearchRooms) sıcak yolu. Testler iki şeyi
// korur: davranış (minimal kombinasyon + misafir dağıtımı) ve sınırlar (derinlik/aday tavanı).
public sealed class RoomCombinationPlannerTests
{
    private static CombinationRoom Room(int id, int capacity, int baseGuests = 2, int maxChildren = 0)
        => new(id, capacity, baseGuests, maxChildren);

    // Heritage profili: 13 oda 2-3 kişilik, 1 suit 4 kişilik.
    private static List<CombinationRoom> HeritageRooms() =>
    [
        Room(1, 2), Room(2, 2), Room(3, 2), Room(4, 2),
        Room(5, 3, maxChildren: 1), Room(6, 3, maxChildren: 1), Room(7, 3, maxChildren: 1), Room(8, 3, maxChildren: 1),
        Room(9, 2), Room(10, 2), Room(11, 3, maxChildren: 1), Room(12, 3, maxChildren: 1),
        Room(13, 2), Room(14, 4, maxChildren: 1)
    ];

    [Fact]
    public void Tek_Odaya_Sigan_Grup_Icin_Kombinasyon_Uretilmez()
    {
        // 2 kişi tek odaya sığar; kombinasyonlar en az iki odadan oluşur.
        var plans = RoomCombinationPlanner.Plan([Room(1, 2), Room(2, 2)], guestCount: 2, childCount: 0);

        Assert.All(plans, p => Assert.True(p.Rooms.Count >= 2));
    }

    [Fact]
    public void Kombinasyon_Kapasitesi_Talebi_Karsilar()
    {
        var plans = RoomCombinationPlanner.Plan(HeritageRooms(), guestCount: 7, childCount: 0);

        Assert.NotEmpty(plans);
        Assert.All(plans, p => Assert.True(p.TotalCapacity >= 7));
    }

    [Fact]
    public void Uretilen_Kombinasyonlar_Minimaldir()
    {
        var rooms = HeritageRooms();
        var plans = RoomCombinationPlanner.Plan(rooms, guestCount: 5, childCount: 0);

        Assert.NotEmpty(plans);
        foreach (var plan in plans)
        {
            // Herhangi bir odayı çıkarınca kapasite talebin altına düşmeli.
            for (var skip = 0; skip < plan.Rooms.Count; skip++)
            {
                var without = plan.Rooms
                    .Where((_, i) => i != skip)
                    .Sum(pr => rooms.First(r => r.Id == pr.RoomId).Capacity);

                Assert.True(without < 5, "Gereğinden büyük kombinasyon üretildi.");
            }
        }
    }

    [Fact]
    public void Misafirler_Kapasiteyi_Asmadan_Dagitilir()
    {
        var rooms = HeritageRooms();
        var plans = RoomCombinationPlanner.Plan(rooms, guestCount: 9, childCount: 0);

        Assert.NotEmpty(plans);
        foreach (var plan in plans)
        {
            Assert.Equal(9, plan.Rooms.Sum(r => r.GuestCount));
            foreach (var planRoom in plan.Rooms)
            {
                var capacity = rooms.First(r => r.Id == planRoom.RoomId).Capacity;
                Assert.InRange(planRoom.GuestCount, 0, capacity);
            }
        }
    }

    [Fact]
    public void Cocuk_Limiti_Yetmeyen_Kombinasyon_Uretilmez()
    {
        // Yalnızca çocuk kabul etmeyen odalar: çocuklu talep karşılanamaz.
        var rooms = new List<CombinationRoom> { Room(1, 4, maxChildren: 0), Room(2, 4, maxChildren: 0) };

        var plans = RoomCombinationPlanner.Plan(rooms, guestCount: 6, childCount: 2);

        Assert.Empty(plans);
    }

    [Fact]
    public void Aday_Sayisi_Tavani_Asilmaz()
    {
        var plans = RoomCombinationPlanner.Plan(HeritageRooms(), guestCount: 8, childCount: 0, maxCandidates: 10);

        Assert.True(plans.Count <= 10);
    }

    [Fact]
    public void Derinlik_Tavani_Asilmaz()
    {
        var plans = RoomCombinationPlanner.Plan(HeritageRooms(), guestCount: 12, childCount: 0, maxRoomsPerCombination: 3);

        Assert.All(plans, p => Assert.True(p.Rooms.Count <= 3));
    }

    [Fact]
    public void Karsilanamayan_Talep_Bos_Doner()
    {
        // Toplam kapasite 36; 50 kişilik talep karşılanamaz ve arama patlamamalı.
        var plans = RoomCombinationPlanner.Plan(HeritageRooms(), guestCount: 50, childCount: 0);

        Assert.Empty(plans);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void Gecersiz_Kisi_Sayisi_Bos_Doner(int guestCount)
    {
        Assert.Empty(RoomCombinationPlanner.Plan(HeritageRooms(), guestCount, childCount: 0));
    }

    [Fact]
    public void Bos_Oda_Listesi_Bos_Doner()
    {
        Assert.Empty(RoomCombinationPlanner.Plan([], guestCount: 4, childCount: 0));
    }

    [Fact]
    public void Arama_Sinirli_Surede_Biter()
    {
        // Eski özyineleme 14 odada saniyeler sürüyordu; saf arama milisaniyeler almalı.
        // 04.10.2026: tam pakette paralel yük ve ilk JIT ölçümü şişiriyordu (516 ms) — bir ısınma turu,
        // sonra üç ölçümün en iyisi. Saniyeler süren gerileme yine yakalanır.
        static long Measure()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (var guests = 2; guests <= 12; guests++)
            {
                RoomCombinationPlanner.Plan(HeritageRooms(), guests, childCount: 0);
            }
            return sw.ElapsedMilliseconds;
        }

        Measure();
        var best = Enumerable.Range(0, 3).Min(_ => Measure());

        Assert.True(best < 500, $"Arama beklenenden yavaş: {best} ms");
    }
}
