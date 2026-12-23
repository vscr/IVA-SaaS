using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Heritage GuestProfileTests (Faz 6.8b) servis düzeyinde + SaaS eki. Misafir ayrı kayıt değildir: aynı telefon (son 10 hane;
// yoksa e-posta) ile gelen acente dışı rezervasyonlar bir misafirdir. Not ve kara liste anahtara ve OTELE bağlıdır.
// SaaS farkı: hedefte "Gelmedi" durumu ve kişisel veri silme yok; HTTP fabrikası yerine servis ve PostgreSQL.
public sealed class GuestProfileTests
{
    [Fact]
    public void Anahtar_Telefonun_Son_On_Hanesi_Yoksa_Kucuk_Harf_E_Posta()
    {
        Assert.Equal("p:5321112233", GuestKey.Of("+90 (532) 111 22 33", "x@y.z"));
        Assert.Equal(GuestKey.Of("0532 111 2233", null), GuestKey.Of("00905321112233", null));
        Assert.Equal("e:ad@ornek.com", GuestKey.Of("  ", " Ad@Ornek.com "));
        Assert.Null(GuestKey.Of(null, " "));
        Assert.Null(GuestKey.Of("abc", null));
    }

    private sealed record Seeded(int First, int Second, int Cancelled, int Agency, int Other, int NoContact);

    private static Reservation Stay(int roomId, string name, string? phone, string? email, DateTime checkIn, int nights,
        ReservationStatus status = ReservationStatus.CheckedOut, decimal total = 2000m, decimal paid = 0m,
        string source = ReservationSources.Direct) => new()
    {
        RoomId = roomId, GuestName = name, GuestPhone = phone, GuestEmail = email, GuestCount = 2, Source = source,
        PaymentMethod = PaymentMethods.BankTransfer, Currency = "TL", Status = status, TotalPrice = total, PaidAmount = paid,
        CheckInDate = checkIn, CheckOutDate = checkIn.AddDays(nights)
    };

    private static async Task<Seeded> SeedHotelAsync(ApplicationDbContext db)
    {
        var room = new Room { RoomCode = "GP1", Name = "Oda", Capacity = 4, BaseGuestCount = 2, BasePrice = 1000, IsActive = true };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        var t = DateTime.Today;
        // Aynı misafir, telefon farklı yazılmış: +90 532… ve 0532….
        var first = Stay(room.Id, "Ayşe Yılmaz", "+90 532 111 22 33", "ayse@example.invalid", t.AddDays(-60), 3, total: 3000m, paid: 3000m);
        var second = Stay(room.Id, "Ayse Yilmaz", "0532 111 2233", null, t.AddDays(10), 2, ReservationStatus.Confirmed, total: 2000m, paid: 500m);
        var cancelled = Stay(room.Id, "Ayşe Yılmaz", "05321112233", null, t.AddDays(-30), 2, ReservationStatus.Cancelled, total: 1800m, paid: 300m);
        var agency = Stay(room.Id, "Acente Misafiri", "0532 111 22 33", null, t.AddDays(-10), 2, source: ReservationSources.Agency);
        var other = Stay(room.Id, "Mehmet Kaya", null, "Mehmet@Example.invalid", t.AddDays(-5), 1);
        var noContact = Stay(room.Id, "İsimsiz", null, null, t.AddDays(-3), 1);
        db.Reservations.AddRange(first, second, cancelled, agency, other, noContact);
        await db.SaveChangesAsync();
        return new Seeded(first.Id, second.Id, cancelled.Id, agency.Id, other.Id, noContact.Id);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Profil_liste_not_ve_kara_liste_otel_icinde_kalir()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            platform.Tenants.AddRange(new Tenant { Id = a, Slug = "guest-a", Name = "A", IsActive = true },
                new Tenant { Id = b, Slug = "guest-b", Name = "B", IsActive = true });
            await platform.SaveChangesAsync();

            Seeded sa, sb;
            await using (var hotelA = new ApplicationDbContext(options, new TestTenant(a))) sa = await SeedHotelAsync(hotelA);
            await using (var hotelB = new ApplicationDbContext(options, new TestTenant(b))) sb = await SeedHotelAsync(hotelB);

            // --- Profil: aynı telefonu birleştirir, acenteyi katmaz, sayılar Heritage kuralıyla ---
            await using (var db = new ApplicationDbContext(options, new TestTenant(a)))
            {
                var guests = new GuestProfileService(db);
                var profile = await guests.GetByReservationAsync(sa.Second);
                Assert.NotNull(profile);
                Assert.True(profile!.HasKey);
                Assert.Equal(new[] { sa.Second, sa.Cancelled, sa.First }, profile.Reservations.Select(r => r.Id));
                Assert.Equal(2, profile.StayCount);                  // iptal konaklama sayılmaz
                Assert.Equal(5, profile.Nights);
                Assert.Equal(3000m + 2000m + 300m, profile.Revenue); // iptal: alınan tutar
                Assert.Equal(1500m, profile.Balance);                // yalnız odayı tutan kayıtların kalanı
                Assert.Equal(1, profile.CancelledCount);
                Assert.Equal(1, profile.OtherStayCount);

                var agency = await guests.GetByReservationAsync(sa.Agency);
                Assert.True(agency!.IsAgency);
                Assert.Empty(agency.Reservations);
                Assert.False((await guests.GetByReservationAsync(sa.NoContact))!.HasKey);
                Assert.Null(await guests.GetByReservationAsync(999999));
                // Başka otelin rezervasyonu bu otelde görünmez.
                Assert.Null(await guests.GetByReservationAsync(sb.Second));

                // --- Liste: arama, süzgeç, yaklaşan konaklama önce ---
                var all = await guests.ListAsync(new GuestListQuery());
                Assert.Equal(new[] { sa.Second, sa.Other }, all.Items.Select(g => g.ReservationId)); // acente ve iletişimsiz yok
                Assert.Equal(2, all.TotalCount);
                Assert.Equal(new[] { sa.Second }, (await guests.ListAsync(new GuestListQuery { Search = "111 22" })).Items.Select(g => g.ReservationId));
                Assert.Equal(new[] { sa.Other }, (await guests.ListAsync(new GuestListQuery { Search = "mehmet@example" })).Items.Select(g => g.ReservationId));
                Assert.Equal(new[] { sa.Second }, (await guests.ListAsync(new GuestListQuery { Filter = "returning" })).Items.Select(g => g.ReservationId));
                Assert.Empty((await guests.ListAsync(new GuestListQuery { Filter = "blacklist" })).Items);

                // --- Not / kara liste kuralları ---
                Assert.Contains("Telefon ya da e-posta olmadan", (await guests.SaveAsync(sa.NoContact, "not", true, "x")).Error);
                Assert.Contains("Acente", (await guests.SaveAsync(sa.Agency, "not", false, "x")).Error);
                Assert.Contains("en fazla", (await guests.SaveAsync(sa.Other, new string('a', 1001), false, "x")).Error);
                Assert.Equal(0, await db.GuestProfiles.CountAsync());

                Assert.True((await guests.SaveAsync(sa.First, "  Sessiz oda ister ", true, "Otel A Sahibi")).Success);
                var saved = await guests.GetByReservationAsync(sa.Second);   // aynı misafirin başka rezervasyonundan okunur
                Assert.Equal("Sessiz oda ister", saved!.Note);
                Assert.True(saved.IsBlacklisted);
                Assert.Equal("Otel A Sahibi", saved.NoteUpdatedBy);
                Assert.Equal(new[] { sa.Second }, (await guests.ListAsync(new GuestListQuery { Filter = "blacklist" })).Items.Select(g => g.ReservationId));
                Assert.Contains("p:5321112233", await guests.BlacklistedKeysAsync());

                var lookup = await guests.LookupAsync("0532 111 22 33", null, excludeReservationId: null);
                Assert.True(lookup.Found);
                Assert.True(lookup.IsBlacklisted);
                Assert.Equal(sa.Second, lookup.ReservationId);
                Assert.Equal(2, lookup.StayCount);
                Assert.False((await guests.LookupAsync("0555 000 00 00", null, null)).Found);
            }

            // --- Aynı telefon diğer otelde: not ve kara liste görünmez, ayrı satır açılabilir ---
            await using (var db = new ApplicationDbContext(options, new TestTenant(b)))
            {
                var guests = new GuestProfileService(db);
                var profile = await guests.GetByReservationAsync(sb.Second);
                Assert.Null(profile!.Note);
                Assert.False(profile.IsBlacklisted);
                Assert.Empty(await guests.BlacklistedKeysAsync());
                Assert.False((await guests.LookupAsync("0532 111 22 33", null, null)).IsBlacklisted);
                Assert.True((await guests.SaveAsync(sb.Second, "B otelinin notu", false, "B")).Success);
            }
            Assert.Equal(2, await platform.GuestProfiles.IgnoreQueryFilters().CountAsync(p => p.Key == "p:5321112233"));

            // --- Not ve kara liste boşaltılınca satır silinir ---
            await using (var db = new ApplicationDbContext(options, new TestTenant(a)))
            {
                var guests = new GuestProfileService(db);
                Assert.True((await guests.SaveAsync(sa.Second, "  ", false, "x")).Success);
                Assert.Equal(0, await db.GuestProfiles.CountAsync());
            }
            Assert.Equal(1, await platform.GuestProfiles.IgnoreQueryFilters().CountAsync());
        }
        finally
        {
            await platform.Database.EnsureDeletedAsync();
        }
    }

    // Heritage "eski misafir" kuralı: bu girişten KESİN önce iptal dışı, acente dışı farklı bir giriş günü; aynı gün açılan
    // çok odalı grup kendini etiketlemez. Kara liste rozeti aynı anahtarla. Liste, detay ve Bugün ekranı GuestBadges kullanır.
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Rozetler_eski_misafiri_ve_kara_listeyi_otel_icinde_isaretler()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            platform.Tenants.AddRange(new Tenant { Id = a, Slug = "badge-a", Name = "A", IsActive = true },
                new Tenant { Id = b, Slug = "badge-b", Name = "B", IsActive = true });
            await platform.SaveChangesAsync();

            Seeded sa, sb;
            int groupFirst, groupSecond, onlyCancelledBefore;
            await using (var hotelA = new ApplicationDbContext(options, new TestTenant(a)))
            {
                sa = await SeedHotelAsync(hotelA);
                var roomId = await hotelA.Rooms.Select(r => r.Id).FirstAsync();
                var day = DateTime.Today.AddDays(40);
                var g1 = Stay(roomId, "Grup", "0544 000 00 01", null, day, 2, ReservationStatus.Confirmed);
                var g2 = Stay(roomId, "Grup", "0544 000 00 01", null, day, 2, ReservationStatus.Confirmed);
                var cancelledBefore = Stay(roomId, "Can", "0544 000 00 02", null, day.AddDays(-20), 1, ReservationStatus.Cancelled);
                var after = Stay(roomId, "Can", "0544 000 00 02", null, day, 1, ReservationStatus.Confirmed);
                hotelA.Reservations.AddRange(g1, g2, cancelledBefore, after);
                await hotelA.SaveChangesAsync();
                (groupFirst, groupSecond, onlyCancelledBefore) = (g1.Id, g2.Id, after.Id);
            }
            await using (var hotelB = new ApplicationDbContext(options, new TestTenant(b))) sb = await SeedHotelAsync(hotelB);

            await using (var db = new ApplicationDbContext(options, new TestTenant(a)))
            {
                var guests = new GuestProfileService(db);
                var badges = await guests.BadgesAsync([sa.First, sa.Second, sa.Cancelled, sa.Agency, sa.Other, sa.NoContact,
                    groupFirst, groupSecond, onlyCancelledBefore, sb.Second]);
                Assert.Equal(new GuestBadge(true, 1, false), badges[sa.Second]);   // 60 gün önceki konaklama
                Assert.Equal(new GuestBadge(true, 1, false), badges[sa.Cancelled]); // iptal kayıt da geçmişe bakar
                Assert.False(badges.ContainsKey(sa.First));                        // ilk konaklama
                Assert.False(badges.ContainsKey(sa.Agency));                       // acente kapsam dışı
                Assert.False(badges.ContainsKey(sa.NoContact));
                Assert.False(badges.ContainsKey(groupFirst));                      // aynı gün grup kendini etiketlemez
                Assert.False(badges.ContainsKey(groupSecond));
                Assert.False(badges.ContainsKey(onlyCancelledBefore));             // önceki kayıt iptal: konaklama değil
                Assert.False(badges.ContainsKey(sb.Second));                       // başka otelin kaydı görünmez

                Assert.True((await guests.SaveAsync(sa.Other, null, true, "x")).Success);
                Assert.Equal(new GuestBadge(false, 0, true), (await guests.BadgesAsync([sa.Other]))[sa.Other]);

                var today = await new DashboardService(db).GetDashboardDataAsync(DateTime.Today.AddDays(10));
                Assert.Contains(today.Arrivals, s => s.Id == sa.Second && !s.IsBlacklistedGuest);
            }
            await using (var db = new ApplicationDbContext(options, new TestTenant(b)))
            {
                // Aynı e-posta B otelinde kara listede değil.
                Assert.Empty(await new GuestProfileService(db).BadgesAsync([sb.Other]));
            }
        }
        finally
        {
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}
