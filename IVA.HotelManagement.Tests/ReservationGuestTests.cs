using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Heritage KBS konaklayanları (KBS-1): belge no otel bazlı şifreli, parmak izi otelin anahtarıyla; Heritage doğrulama
// kuralları; kişi sayısı + 3 sınırı; KBS'de aktif kayıt silinemez; Günlük KBS kovaları; otel ayrımı; Staff menüde görmez.
public sealed class ReservationGuestTests
{
    private const string Tc = "10000000146";

    [Fact]
    public void Gunluk_KBS_menusu_on_buroya_gorunmez()
    {
        static HashSet<string> Keys(bool staff) => AdminMenu.Build(_ => true, isAdmin: !staff, isTenantOwner: false,
                tenantHosting: true, icalEnabled: false, agencyEnabled: false, extraServicesEnabled: false,
                channexEnabled: false, isStaff: staff)
            .SelectMany(g => g.Items).Select(i => i.Key).ToHashSet();
        Assert.Contains("KbsDaily", Keys(staff: false));
        Assert.DoesNotContain("KbsDaily", Keys(staff: true));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Konaklayan_sifreli_kaydedilir_kurallar_ve_otel_ayrimi()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var protection = new EphemeralDataProtectionProvider();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var d = DateTime.Today;
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            platform.Tenants.AddRange(new Tenant { Id = a, Slug = "kbs-a", Name = "A", IsActive = true },
                new Tenant { Id = b, Slug = "kbs-b", Name = "B", IsActive = true });
            await platform.SaveChangesAsync();

            int arrival, inHouse, departure;
            await using (var seed = new ApplicationDbContext(options, new TestTenant(a)))
            {
                var r1 = new Room { Name = "Deniz", RoomCode = "101", Capacity = 2, BasePrice = 1000, IsActive = true };
                var r2 = new Room { Name = "Bahçe", RoomCode = "102", Capacity = 2, BasePrice = 1000, IsActive = true };
                seed.Rooms.AddRange(r1, r2);
                await seed.SaveChangesAsync();
                var arr = Booking(r2.Id, d, d.AddDays(2), "Gelen Misafir", ReservationStatus.Confirmed, passport: Tc);
                var stay = Booking(r1.Id, d.AddDays(-2), d.AddDays(1), "Kalan Misafir", ReservationStatus.CheckedIn);
                var dep = Booking(r1.Id, d.AddDays(-3), d, "Çıkan Misafir", ReservationStatus.CheckedIn, passport: "u 1234-567");
                seed.Reservations.AddRange(arr, stay, dep,
                    Booking(r2.Id, d, d.AddDays(1), "İptal", ReservationStatus.Cancelled),
                    Booking(r2.Id, d.AddDays(3), d.AddDays(5), "Gelecek", ReservationStatus.Confirmed));
                await seed.SaveChangesAsync();
                (arrival, inHouse, departure) = (arr.Id, stay.Id, dep.Id);
            }

            await using var db = new ApplicationDbContext(options, new TestTenant(a));
            var protector = new TenantSensitiveDataProtector(db, protection);
            var service = new ReservationGuestService(db, protector);

            // Günlük KBS: iptal ve gelecek hariç; odaya göre.
            var daily = await service.GetDailyAsync(d.AddHours(15));
            Assert.Equal(new[] { departure, inHouse, arrival }, daily.Select(r => r.Id));
            Assert.Equal("Onaylandı", daily.Single(r => r.Id == arrival).Status);
            Assert.Equal(2, daily.Single(r => r.Id == arrival).NightCount);

            var prefill = await service.GetIdentityNumbersAsync([arrival, inHouse, departure]);
            Assert.Equal((GuestDocumentType.TurkishIdentity, Tc), prefill[arrival]);
            Assert.Equal(GuestDocumentType.Passport, prefill[departure].Type);
            Assert.False(prefill.ContainsKey(inHouse));

            // T.C. kimlik: ad/soyad gerekmez, ülke TURKIYE; numara yalnız şifreli.
            Assert.Equal((true, (string?)null), await service.AddAsync(Input(arrival, GuestDocumentType.TurkishIdentity, " 100 000 001 46 ")));
            var stored = await db.ReservationGuests.AsNoTracking().SingleAsync();
            Assert.StartsWith(TenantSensitiveDataProtector.Prefix, stored.DocumentNumberEncrypted);
            Assert.DoesNotContain(Tc, stored.DocumentNumberEncrypted);
            Assert.Equal(Tc, protector.Unprotect(ReservationGuestService.DocumentPurpose, stored.DocumentNumberEncrypted));
            Assert.Equal(("0146", "TURKIYE"), (stored.DocumentLastFour, stored.CountryCode));
            Assert.Equal(a, stored.TenantId);

            // Aynı belge aynı rezervasyonda ikinci kez eklenemez; başka rezervasyonda eklenebilir.
            Assert.Equal("Bu kimlik/belge rezervasyona zaten eklenmiş.",
                (await service.AddAsync(Input(arrival, GuestDocumentType.TurkishIdentity, Tc))).Error);
            Assert.True((await service.AddAsync(Input(inHouse, GuestDocumentType.TurkishIdentity, Tc))).Success);

            // Heritage doğrulamaları.
            Assert.Equal("T.C./Yabancı Kimlik Numarası 11 rakam olmalıdır.",
                (await service.AddAsync(Input(arrival, GuestDocumentType.ForeignIdentity, "123", "Ali", "Veli"))).Error);
            Assert.Equal("Konaklayanın adı ve soyadı zorunludur.",
                (await service.AddAsync(Input(arrival, GuestDocumentType.Passport, "P123456", country: "GERMANY", birth: new DateTime(1990, 1, 1)))).Error);
            Assert.Equal("Pasaportlu yabancı misafir için ülke zorunludur.",
                (await service.AddAsync(Input(arrival, GuestDocumentType.Passport, "P123456", "Hans", "Müller", birth: new DateTime(1990, 1, 1)))).Error);
            Assert.Equal("Ülke listeden seçilmelidir.",
                (await service.AddAsync(Input(arrival, GuestDocumentType.Passport, "P123456", "Hans", "Müller", "ATLANTIS", new DateTime(1990, 1, 1)))).Error);
            Assert.Equal("Pasaportlu yabancı misafir için doğum tarihi zorunludur.",
                (await service.AddAsync(Input(arrival, GuestDocumentType.Passport, "P123456", "Hans", "Müller", "GERMANY"))).Error);

            // Sınır: kişi sayısı (2) + 3 = 5.
            for (var i = 0; i < 4; i++)
                Assert.True((await service.AddAsync(Input(arrival, GuestDocumentType.Passport, $"P12345{i}", "Hans", "Müller",
                    "germany", new DateTime(1990, 1, 1)))).Success);
            Assert.Equal("Konaklayan sayısı sınırı (5) aşılamaz.",
                (await service.AddAsync(Input(arrival, GuestDocumentType.Passport, "P999999", "Hans", "Müller", "GERMANY", new DateTime(1990, 1, 1)))).Error);

            var guests = await service.GetByReservationAsync(arrival);
            Assert.Equal(5, guests.Count);
            Assert.Equal("•••• 0146", guests[0].MaskedDocumentNumber);
            Assert.Equal("GERMANY", guests[1].CountryCode);

            // Düzenleme: belge no boşsa korunur; başka konaklayanın belgesine çevrilemez.
            var hans = guests[1];
            Assert.True((await service.UpdateAsync(hans.Id, Input(arrival, GuestDocumentType.Passport, "", "Hans", "Schmidt", "GERMANY", new DateTime(1991, 2, 3)))).Success);
            var edited = await db.ReservationGuests.AsNoTracking().SingleAsync(g => g.Id == hans.Id);
            Assert.Equal(("Schmidt", "3450", new DateTime(1991, 2, 3)), (edited.LastName, edited.DocumentLastFour, edited.BirthDate));
            Assert.Equal("Bu kimlik/belge rezervasyona zaten eklenmiş.",
                (await service.UpdateAsync(hans.Id, Input(arrival, GuestDocumentType.TurkishIdentity, Tc))).Error);

            // KBS'de aktif kaydı olan silinemez; çıkışı bildirilmiş olan logla birlikte silinir.
            var entity = await db.ReservationGuests.SingleAsync(g => g.Id == hans.Id);
            entity.KbsEntryAt = DateTime.UtcNow;
            db.KbsNotificationLogs.Add(new KbsNotificationLog { ReservationGuestId = hans.Id, Operation = "Entry", Success = true });
            await db.SaveChangesAsync();
            Assert.Equal("KBS girişi yapılmış konaklayan silinemez. Önce KBS çıkışı bildirin.", (await service.DeleteAsync(hans.Id)).Error);
            Assert.Equal(("Entry", true), (await service.GetByReservationAsync(arrival))
                .Where(g => g.Id == hans.Id).Select(g => (g.LastKbsOperation, g.LastKbsSuccess == true)).Single());
            entity.KbsExitAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
            Assert.True((await service.DeleteAsync(hans.Id)).Success);
            Assert.Equal(0, await db.KbsNotificationLogs.CountAsync());

            // Otel ayrımı: B, A'nın konaklayanlarını görmez, A'nın şifreli değerini çözemez; aynı belgenin parmak izi farklı.
            await using var other = new ApplicationDbContext(options, new TestTenant(b));
            var otherProtector = new TenantSensitiveDataProtector(other, protection);
            var otherService = new ReservationGuestService(other, otherProtector);
            Assert.Empty(await otherService.GetByReservationAsync(arrival));
            Assert.Empty(await otherService.GetDailyAsync(d));
            Assert.Equal("Rezervasyon bulunamadı.", (await otherService.AddAsync(Input(arrival, GuestDocumentType.TurkishIdentity, Tc))).Error);
            Assert.Equal((false, "Konaklayan bulunamadı."), await otherService.DeleteAsync(stored.Id));
            Assert.Throws<InvalidOperationException>(() =>
                otherProtector.Unprotect(ReservationGuestService.DocumentPurpose, stored.DocumentNumberEncrypted));
            Assert.NotEqual(stored.DocumentFingerprint, await otherProtector.FingerprintAsync(ReservationGuestService.DocumentPurpose, Tc));
            Assert.Equal(stored.DocumentFingerprint,
                await new TenantSensitiveDataProtector(new ApplicationDbContext(options, new TestTenant(a)), protection)
                    .FingerprintAsync(ReservationGuestService.DocumentPurpose, Tc));
        }
        finally
        {
            await platform.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task Otel_baglami_olmadan_kayit_reddedilir()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql("Host=localhost;Database=unused").Options;
        await using var db = new ApplicationDbContext(options);
        var service = new ReservationGuestService(db, new TenantSensitiveDataProtector(db, new EphemeralDataProtectionProvider()));
        var (success, error) = await service.AddAsync(Input(1, GuestDocumentType.TurkishIdentity, Tc));
        Assert.False(success);
        Assert.Equal("Konaklayan kimlik bilgileri otel bağlamı olmadan kaydedilemez.", error);
    }

    private static ReservationGuestInputDto Input(int reservationId, GuestDocumentType type, string number,
        string? first = null, string? last = null, string? country = null, DateTime? birth = null) => new()
    {
        ReservationId = reservationId, DocumentType = type, DocumentNumber = number, FirstName = first, LastName = last,
        CountryCode = country, BirthDate = birth
    };

    private static Reservation Booking(int roomId, DateTime checkIn, DateTime checkOut, string name, ReservationStatus status,
        string? passport = null) => new()
    {
        RoomId = roomId, CheckInDate = checkIn, CheckOutDate = checkOut, GuestName = name, GuestCount = 2, Status = status,
        Currency = "TL", TotalPrice = 3000, PaymentMethod = PaymentMethods.Cash, PassportNumber = passport
    };

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}
