using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Controllers.Admin;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Heritage (01–06.10.2026) kimlik numarası: Reservation.PassportNumber otel bazlı şifreli, tür ayrı sütunda; eski düz metin açılışta
// otel otel şifrelenir; okuma fail-soft; zorunluluk panel ayarı. KBS önden doldurma şifreli değeri çözer.
public sealed class ReservationIdentityTests
{
    private const string Tc = "10000000146";

    [Fact]
    public void Koruma_yazmada_kati_okumada_yumusak()
    {
        Assert.Null(PassportProtection.Protect(null, Tc));          // koruyucu yoksa kaydedilmez
        Assert.Null(PassportProtection.Protect(null, "  "));
        Assert.Equal("P1234567", PassportProtection.Reveal(null, "P1234567"));   // eski düz metin aynen
        Assert.Null(PassportProtection.Reveal(null, "enc:v1:abc"));              // çözülemeyen gösterilmez
        Assert.True(GuestIdentity.IsRequired(new Dictionary<string, string?> { [GuestIdentity.RequiredKey] = "true" }, canEncrypt: true));
        Assert.False(GuestIdentity.IsRequired(new Dictionary<string, string?> { [GuestIdentity.RequiredKey] = "true" }, canEncrypt: false));
        Assert.Equal("T.C. Kimlik No", GuestIdentity.Label(GuestDocumentType.TurkishIdentity));
        Assert.Equal("Kimlik / Pasaport No", GuestIdentity.Label(null));
    }

    [Fact]
    public async Task Site_ayari_zorunlulugu_acar_kapatir()
    {
        var settings = new MemorySettings();
        var http = new DefaultHttpContext();
        var controller = new SiteSettingsController(settings, null!, null!, null!, null!)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new NoTempData())
        };
        await controller.UpdateIdentityRequirement(true, "genel");
        Assert.Equal("true", settings.Values[GuestIdentity.RequiredKey]);
        var back = await controller.UpdateIdentityRequirement(false, "kurallar");
        Assert.Null(settings.Values[GuestIdentity.RequiredKey]);
        Assert.Equal("/Admin/StayRules", Assert.IsType<RedirectResult>(back).Url);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Sifreli_kayit_duzenleme_eski_kayit_donusumu_ve_otel_ayrimi()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var protection = new EphemeralDataProtectionProvider();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            platform.Tenants.AddRange(new Tenant { Id = a, Slug = "kv-a", Name = "A", IsActive = true },
                new Tenant { Id = b, Slug = "kv-b", Name = "B", IsActive = true });
            await platform.SaveChangesAsync();

            int legacyA, legacyB, created;
            await using (var seedB = new ApplicationDbContext(options, new TestTenant(b)))
            {
                var room = Room("B1");
                seedB.Rooms.Add(room);
                await seedB.SaveChangesAsync();
                var r = Booking(room.Id, "Başka", "X9876543");
                seedB.Reservations.Add(r);
                await seedB.SaveChangesAsync();
                legacyB = r.Id;
            }

            await using var db = new ApplicationDbContext(options, new TestTenant(a));
            var protector = new TenantSensitiveDataProtector(db, protection);
            var roomA = Room("101");
            db.Rooms.Add(roomA);
            await db.SaveChangesAsync();
            var legacy = Booking(roomA.Id, "Eski Kayıt", Tc);      // şifreleme öncesi düz metin
            db.Reservations.Add(legacy);
            await db.SaveChangesAsync();
            legacyA = legacy.Id;

            // Açılış işi: yalnız bu otelin düz metinleri; tür doldurulur; ikinci çalışma bir şey yapmaz.
            Assert.Equal(1, await LegacyPassportEncryption.RunAsync(db, protector, NullLogger.Instance));
            Assert.Equal(0, await LegacyPassportEncryption.RunAsync(db, protector, NullLogger.Instance));
            var row = await db.Reservations.AsNoTracking().SingleAsync(r => r.Id == legacyA);
            Assert.StartsWith("enc:v1:", row.PassportNumber);
            Assert.Equal(GuestDocumentType.TurkishIdentity, row.IdentityDocumentType);
            Assert.Equal("X9876543", await platform.Reservations.IgnoreQueryFilters().Where(r => r.Id == legacyB)
                .Select(r => r.PassportNumber).SingleAsync());

            var service = Service(db, a, protector);

            // Yeni kayıt (panel): şifreli + tür; onay/düzenleme ekranında çözülmüş.
            var (ok, error, id) = await service.CreateReservationAsync(new ReservationCreateDto
            {
                RoomId = roomA.Id, CheckInDate = DateTime.Today.AddDays(10), CheckOutDate = DateTime.Today.AddDays(12),
                GuestName = "Hans", GuestCount = 2, PassportNumber = "C01X00T47", IdentityDocumentType = GuestDocumentType.Passport,
                IsAdminOverride = true, TotalPriceOverride = 2000, Source = ReservationSources.Direct, PaymentMethod = PaymentMethods.Cash
            });
            Assert.True(ok, error);
            created = id!.Value;
            var stored = await db.Reservations.AsNoTracking().SingleAsync(r => r.Id == created);
            Assert.StartsWith("enc:v1:", stored.PassportNumber);
            Assert.Equal(GuestDocumentType.Passport, stored.IdentityDocumentType);
            Assert.Equal(("C01X00T47", GuestDocumentType.Passport),
                ((await service.GetConfirmationAsync(created))!.PassportNumber, (await service.GetConfirmationAsync(created))!.IdentityDocumentType));

            // Düzenleme: aynı numara yeniden şifrelenmez; değişen numara türüyle yeniden yazılır; boş numara silinir.
            var edit = (await service.GetForEditAsync(created))!;
            Assert.Equal("C01X00T47", edit.PassportNumber);
            edit.GuestName = "Hans Müller";
            Assert.True((await service.UpdateReservationAsync(edit)).Success);
            db.ChangeTracker.Clear();
            Assert.Equal(stored.PassportNumber, (await db.Reservations.AsNoTracking().SingleAsync(r => r.Id == created)).PassportNumber);
            edit = (await service.GetForEditAsync(created))!;
            edit.PassportNumber = Tc;
            Assert.True((await service.UpdateReservationAsync(edit)).Success);
            db.ChangeTracker.Clear();
            Assert.Equal((Tc, GuestDocumentType.TurkishIdentity), ((await service.GetForEditAsync(created))!.PassportNumber,
                (await db.Reservations.AsNoTracking().SingleAsync(r => r.Id == created)).IdentityDocumentType));
            edit = (await service.GetForEditAsync(created))!;
            edit.PassportNumber = "";
            Assert.True((await service.UpdateReservationAsync(edit)).Success);
            db.ChangeTracker.Clear();
            var cleared = await db.Reservations.AsNoTracking().SingleAsync(r => r.Id == created);
            Assert.Equal((null, null), (cleared.PassportNumber, (GuestDocumentType?)cleared.IdentityDocumentType));

            // KBS önden doldurma şifreli değeri çözer.
            var prefill = await new ReservationGuestService(db, protector).GetIdentityNumbersAsync([legacyA, created]);
            Assert.Equal((GuestDocumentType.TurkishIdentity, Tc), prefill[legacyA]);
            Assert.False(prefill.ContainsKey(created));

            // Başka otel bağlamında A'nın şifreli değeri çözülmez (fail-soft: gösterilmez).
            await using var other = new ApplicationDbContext(options, new TestTenant(b));
            Assert.Null(PassportProtection.Reveal(new TenantSensitiveDataProtector(other, protection), row.PassportNumber));

            // Koruyucusuz servis numarayı kaydetmez (düz metin yazılmaz).
            var plain = Service(db, a, null);
            var (ok2, _, id2) = await plain.CreateReservationAsync(new ReservationCreateDto
            {
                RoomId = roomA.Id, CheckInDate = DateTime.Today.AddDays(20), CheckOutDate = DateTime.Today.AddDays(21),
                GuestName = "Koruyucusuz", GuestCount = 1, PassportNumber = Tc, IsAdminOverride = true, TotalPriceOverride = 1000,
                Source = ReservationSources.Direct, PaymentMethod = PaymentMethods.Cash
            });
            Assert.True(ok2);
            Assert.Null((await db.Reservations.AsNoTracking().SingleAsync(r => r.Id == id2)).PassportNumber);
        }
        finally
        {
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private static ReservationService Service(ApplicationDbContext db, Guid tenant, ISensitiveDataProtector? protector)
    {
        var rooms = new RoomRepository(db);
        var cache = new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), new TestTenant(tenant));
        return new ReservationService(new ReservationRepository(db), rooms, new RoomPricingService(new RoomPricingRepository(db), rooms),
            new BlockedDateService(db, cache), new KeyTranslator(), new ExtraServiceService(db), cache, db, protector: protector);
    }

    private static Room Room(string code) =>
        new() { Name = "Oda " + code, RoomCode = code, Capacity = 4, BasePrice = 1000, IsActive = true };

    private static Reservation Booking(int roomId, string name, string passport) => new()
    {
        RoomId = roomId, CheckInDate = DateTime.Today, CheckOutDate = DateTime.Today.AddDays(2), GuestName = name, GuestCount = 2,
        Status = ReservationStatus.Confirmed, Currency = "TL", TotalPrice = 2000, PaymentMethod = PaymentMethods.Cash,
        PassportNumber = passport
    };

    private sealed class KeyTranslator : ITranslator
    {
        public string this[string key] => key;
        public string Lang => "tr";
        public bool IsRtl => false;
        public string NativeName => "tr";
        public string FlagIcon => "";
        public string Url(string path) => path;
    }

    private sealed class MemorySettings : ISiteSettingService
    {
        public Dictionary<string, string?> Values { get; } = new();
        public Task<string?> GetValueAsync(string key) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task<Dictionary<string, string?>> GetAllAsync() => Task.FromResult(new Dictionary<string, string?>(Values));
        public Task SetValueAsync(string key, string? value)
        {
            Values[key] = value;
            return Task.CompletedTask;
        }
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}
