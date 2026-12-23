using System.Security.Claims;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Web.Controllers.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Stub = IVA.HotelManagement.Tests.NotificationDeliveryTests.Stub;

namespace IVA.HotelManagement.Tests;

// Heritage LookupServiceTests + LookupFlowTests (27.09.2026) ve SaaS eki: rezervasyon kaynağı / ödeme yöntemi enum değil, otelin
// panelden yönettiği tanım (LookupItems). Sistem kodları yazılımda anlam taşır: silinemez, pasife alınamaz. Tanımlar otele aittir;
// gider kategorileri hedefin ayrı tablosunda, Tanım Listeleri ekranının sekmesinde.
public sealed class LookupTests
{
    [Theory]
    [InlineData("Instagram Reklamı", "InstagramReklami")]
    [InlineData("şöför ücreti", "SoforUcreti")]
    [InlineData("2. el eşya", "K2ElEsya")]
    [InlineData("Çok uzun bir kategori adı örneği", "CokUzunBirKategoriAd")]   // 20 karakter
    [InlineData("!!!", "Kayit")]
    public void Yeni_kaydin_kodu_Turkce_addan_uretilir(string name, string expected)
    {
        Assert.Equal(expected, LookupService.UniqueCode(name, []));
        Assert.Equal("Instagram2", LookupService.UniqueCode("Instagram!", ["instagram"]));
    }

    [Fact]
    public void Ad_cozucu_bilinmeyen_kodu_oldugu_gibi_bos_kodu_cizgi_gosterir()
    {
        var names = LookupNames.Defaults(LookupKind.PaymentMethod);
        Assert.Equal("Banka Havalesi", names[PaymentMethods.BankTransfer]);
        Assert.Equal("EskiKod", names["EskiKod"]);
        Assert.Equal("—", names[null]);
        Assert.False(names.Has("EskiKod"));
        Assert.True(LookupCodes.IsProtected(LookupKind.ReservationSource, ReservationSources.Agency));
        Assert.False(LookupCodes.IsProtected(LookupKind.ReservationSource, ReservationSources.Booking));
        Assert.True(LookupCodes.IsOta(PaymentMethods.AirbnbPayment));
    }

    [Fact]
    public void Odeme_sekmesi_Tahsilat_Turleri_adini_tasir_anahtar_ve_izin_ayni()
    {
        // 06.11.2026 kullanıcı kararı: Finans → Ödeme Yöntemleri ile karışmasın; yalnız görünen ad değişti.
        var tab = Assert.Single(LookupController.Tabs, t => t.Kind == LookupKind.PaymentMethod);
        Assert.Equal(("payment-types", "Tahsilat Türleri", "settings.view", "settings.edit"), (tab.Key, tab.Title, tab.ViewPermission, tab.EditPermission));
        Assert.DoesNotContain(LookupController.Tabs, t => t.Title == "Ödeme Yöntemleri");
        var web = Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web");
        var view = File.ReadAllText(Path.Combine(web, "Views", "Admin", "Lookups", "Index.cshtml"));
        Assert.Contains("id=\"collectionTypesHelp\"", view);
        Assert.Contains("SettingsUrl(\"odeme\")", view);
    }

    [Fact]
    public async Task Tablo_bossa_yalniz_korumali_kayitlar_varsayilan_adlariyla_gelir()
    {
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase("lookup-" + Guid.NewGuid()).Options, new TestTenant(Guid.NewGuid()));
        var sources = await new LookupService(db).GetAsync(LookupKind.ReservationSource);

        // Silinebilir varsayılanlar (OTA, Referans) tohumsuz gelmez: silindiyse silinmiş kalsın.
        Assert.Equal(new[] { ReservationSources.Direct, ReservationSources.Agency, ReservationSources.Other }, sources.Select(s => s.Code));
        Assert.All(sources, s => Assert.True(s.IsSystem && s.IsActive && s.Id == 0));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Migration_her_otele_varsayilanlari_ekler_tanimlar_otel_icinde_kalir()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        await using var platform = new ApplicationDbContext(options);
        try
        {
            // Mevcut oteller migration'dan önce var: varsayılanlar ve bayrak migration ile gelir.
            var migrations = (await platform.Database.GetPendingMigrationsAsync()).ToArray();
            var index = Array.FindIndex(migrations, m => m.EndsWith("_AddTenantLookupItems", StringComparison.Ordinal));
            Assert.True(index > 0);
            await platform.GetService<IMigrator>().MigrateAsync(migrations[index - 1]);
            await platform.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "Tenants" ("Id", "Slug", "Name", "IsActive", "CreatedAt", "TimeZoneId", "AllowedModulesJson")
                VALUES ({a}, {"lookup-a"}, {"A"}, {true}, {DateTime.UtcNow}, {"Europe/Istanbul"}, {"[]"}),
                       ({b}, {"lookup-b"}, {"B"}, {true}, {DateTime.UtcNow}, {"Europe/Istanbul"}, {"[]"})
                """);
            await platform.Database.MigrateAsync();

            var cache = new MemoryCache(new MemoryCacheOptions());   // iki otel aynı önbelleği paylaşır
            await using var hotelA = new ApplicationDbContext(options, new TestTenant(a));
            await using var hotelB = new ApplicationDbContext(options, new TestTenant(b));
            var svcA = new LookupService(hotelA, cache);
            var svcB = new LookupService(hotelB, cache);

            Assert.Equal(15, await hotelA.LookupItems.CountAsync());
            Assert.Equal(15, await hotelB.LookupItems.CountAsync());
            Assert.True(await hotelA.SiteSettings.AnyAsync(s => s.Key == DbSeeder.LookupDefaultsSeededKey));
            Assert.Equal(7, (await svcA.GetAsync(LookupKind.ReservationSource)).Count);   // ikisi de önbellekte
            Assert.Equal(7, (await svcB.GetAsync(LookupKind.ReservationSource)).Count);

            // Yeni kayıt: kod addan, "Diğer"in önünde; yazma yalnız o otelin önbelleğini temizler.
            var (ok, error, instagram) = await svcA.CreateAsync(LookupKind.ReservationSource, "Instagram Reklamı");
            Assert.True(ok, error);
            Assert.Equal(("InstagramReklami", false), (instagram!.Code, instagram.IsSystem));
            Assert.True(instagram.SortOrder < 1000);
            Assert.Equal(8, (await svcA.GetAsync(LookupKind.ReservationSource)).Count);
            Assert.Equal(7, (await svcB.GetAsync(LookupKind.ReservationSource)).Count);
            Assert.Contains("zaten var", (await svcA.CreateAsync(LookupKind.ReservationSource, "  instagram reklamı ")).Error);
            Assert.True((await svcB.CreateAsync(LookupKind.ReservationSource, "Instagram Reklamı")).Success);   // başka otel: ayrı kod

            // Sistem kaydı yeniden adlandırılır, pasife alınamaz, silinemez; ad yalnız o otelde değişir.
            var direct = await hotelA.LookupItems.SingleAsync(x => x.Kind == LookupKind.ReservationSource && x.Code == ReservationSources.Direct);
            Assert.True((await svcA.UpdateAsync(direct.Id, "Web Sitesi", isActive: true, sortOrder: 5)).Success);
            Assert.Contains("pasife alınamaz", (await svcA.UpdateAsync(direct.Id, "Web Sitesi", isActive: false, sortOrder: 5)).Error);
            Assert.Contains("silinemez", (await svcA.DeleteAsync(direct.Id)).Error);
            Assert.Equal("Web Sitesi", (await svcA.GetNamesAsync(LookupKind.ReservationSource))[ReservationSources.Direct]);
            Assert.Equal("Direkt", (await svcB.GetNamesAsync(LookupKind.ReservationSource))[ReservationSources.Direct]);
            Assert.False((await svcB.UpdateAsync(direct.Id, "Başka otel", true, 1)).Success);   // başka otelin kaydı bulunmaz

            // Kullanım: rezervasyon kaynağı ve (SaaS) tahsilat satırının yöntemi. Kullanılan silinmez, pasife alınır.
            var room = new Room { Name = "Oda", RoomCode = "101", Capacity = 2, BasePrice = 1000, IsActive = true };
            hotelA.Rooms.Add(room);
            await hotelA.SaveChangesAsync();
            var reservation = new Reservation
            {
                RoomId = room.Id, GuestName = "Ayşe", GuestCount = 1, CheckInDate = DateTime.Today, CheckOutDate = DateTime.Today.AddDays(1),
                Status = ReservationStatus.Confirmed, Currency = "TL", TotalPrice = 1000,
                Source = ReservationSources.Booking, PaymentMethod = PaymentMethods.Cash
            };
            hotelA.Reservations.Add(reservation);
            await hotelA.SaveChangesAsync();
            hotelA.PaymentEntries.Add(new PaymentEntry
            {
                ReservationId = reservation.Id, Date = DateTime.Today, Amount = 100, Kind = PaymentEntryKind.Collection,
                Method = PaymentMethods.AirbnbPayment, CreatedBy = "test"
            });
            await hotelA.SaveChangesAsync();

            Item(hotelA, LookupKind.ReservationSource, ReservationSources.Booking, out var booking);
            Item(hotelA, LookupKind.PaymentMethod, PaymentMethods.AirbnbPayment, out var airbnbPay);
            Item(hotelA, LookupKind.PaymentMethod, PaymentMethods.HotelsPayment, out var hotelsPay);
            Assert.Equal(1, (await svcA.UsageAsync(LookupKind.ReservationSource))[ReservationSources.Booking]);
            Assert.Equal(2, (await svcA.UsageAsync(LookupKind.PaymentMethod)).Values.Sum());
            Assert.Contains("1 kayıtta kullanılıyor", (await svcA.DeleteAsync(booking.Id)).Error);
            Assert.Contains("1 kayıtta kullanılıyor", (await svcA.DeleteAsync(airbnbPay.Id)).Error);
            Assert.True((await svcA.UpdateAsync(booking.Id, "Booking.com", isActive: false, sortOrder: 20)).Success);
            Assert.False(await svcA.ExistsAsync(LookupKind.ReservationSource, ReservationSources.Booking));            // yeni kayda seçilemez
            Assert.True(await svcA.ExistsAsync(LookupKind.ReservationSource, ReservationSources.Booking, activeOnly: false));
            Assert.Equal("Booking.com", (await svcA.GetNamesAsync(LookupKind.ReservationSource))[ReservationSources.Booking]);
            Assert.True(await svcB.ExistsAsync(LookupKind.ReservationSource, ReservationSources.Booking));             // B'de aktif
            Assert.True((await svcA.DeleteAsync(hotelsPay.Id)).Success);                                               // kullanılmıyor

            // Tohum: silinen OTA geri gelmez; doğrudan silinen korumalı kod geri eklenir; kod değişmez.
            await hotelA.Database.ExecuteSqlInterpolatedAsync(
                $"""DELETE FROM "LookupItems" WHERE "TenantId" = {a} AND "Kind" = 2 AND "Code" = {PaymentMethods.Cash}""");
            await DbSeeder.SeedLookupItemsAsync(hotelA);
            Assert.False(await hotelA.LookupItems.AnyAsync(x => x.Code == PaymentMethods.HotelsPayment));
            Assert.True(await hotelA.LookupItems.AnyAsync(x => x.Code == PaymentMethods.Cash && x.IsSystem && x.IsActive));
            Assert.True(await hotelB.LookupItems.AnyAsync(x => x.Code == PaymentMethods.HotelsPayment));

            // Migration'dan sonra açılan otel: ilk tohumda tüm varsayılanlar, ikinci çalışmada değişiklik yok.
            await platform.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "Tenants" ("Id", "Slug", "Name", "IsActive", "CreatedAt", "TimeZoneId", "AllowedModulesJson")
                VALUES ({c}, {"lookup-c"}, {"C"}, {true}, {DateTime.UtcNow}, {"Europe/Istanbul"}, {"[]"})
                """);
            await using (var hotelC = new ApplicationDbContext(options, new TestTenant(c)))
            {
                await DbSeeder.SeedLookupItemsAsync(hotelC);
                await DbSeeder.SeedLookupItemsAsync(hotelC);
                Assert.Equal(16, await hotelC.LookupItems.CountAsync());
                Assert.Equal(1, await hotelC.SiteSettings.CountAsync(s => s.Key == DbSeeder.LookupDefaultsSeededKey));
            }

            // Ekran: Yönetici üç sekmeyi görür; gider sekmesi hedefin gider kategorileri tablosunu yönetir.
            var admin = Controller(hotelA, svcA, Principal("Admin"), _ => false);
            var view = Assert.IsType<ViewResult>(await admin.Index("payment-types"));
            Assert.Equal(3, ((List<LookupController.Tab>)admin.ViewBag.Tabs).Count);
            Assert.Contains(Assert.IsType<List<LookupController.Row>>(view.Model),
                r => r.Code == PaymentMethods.AirbnbPayment && r.Used == 1 && r.IsOta);
            Assert.IsType<RedirectResult>(await admin.Create(LookupController.ExpenseTab, "  Reklam "));
            Assert.IsType<RedirectResult>(await admin.Create(LookupController.ExpenseTab, "Bağış"));
            var reklam = await hotelA.ExpenseCategories.SingleAsync(x => x.Name == "Reklam");
            var bagis = await hotelA.ExpenseCategories.SingleAsync(x => x.Name == "Bağış");
            Assert.True(bagis.SortOrder > reklam.SortOrder);
            hotelA.Expenses.Add(new Expense { Date = DateTime.Today, Amount = 50, Description = "ilan", ExpenseCategoryId = reklam.Id });
            await hotelA.SaveChangesAsync();
            await admin.Delete(reklam.Id, LookupController.ExpenseTab);
            Assert.Contains("silinemez", (string)admin.TempData["ErrorMessage"]!);
            await admin.Update(reklam.Id, LookupController.ExpenseTab, "Reklam", isActive: false, sortOrder: 50);
            await admin.Delete(bagis.Id, LookupController.ExpenseTab);
            hotelA.ChangeTracker.Clear();
            Assert.False((await hotelA.ExpenseCategories.SingleAsync(x => x.Id == reklam.Id)).IsActive);
            Assert.False(await hotelA.ExpenseCategories.AnyAsync(x => x.Id == bagis.Id));
            Assert.IsType<BadRequestResult>(await admin.Create("bilinmeyen", "x"));

            // Site Ayarları'nı görüp düzenleyemeyen yönetici: gider sekmesi yok (izin yok), ekleme reddedilir.
            var viewer = Controller(hotelA, svcA, Principal("Manager"), key => key == "settings.view");
            Assert.IsType<ViewResult>(await viewer.Index(LookupController.ExpenseTab));
            Assert.Equal("sources", ((LookupController.Tab)viewer.ViewBag.Tab).Key);
            Assert.False((bool)viewer.ViewBag.CanEdit);
            Assert.Equal(2, ((List<LookupController.Tab>)viewer.ViewBag.Tabs).Count);
            Assert.IsType<ForbidResult>(await viewer.Create("sources", "Telefon"));
            Assert.IsType<ForbidResult>(await viewer.Delete(instagram.Id, "kaynaklar"));
            Assert.True(await hotelA.LookupItems.AnyAsync(x => x.Id == instagram.Id));

            // Yalnız gider kategorisi izni olan yönetici yalnız o sekmeyi görür ve düzenler.
            var expenses = Controller(hotelA, svcA, Principal("Manager"), key => key.StartsWith("expensecategories."));
            await expenses.Index("sources");
            Assert.Equal(LookupController.ExpenseTab, ((LookupController.Tab)expenses.ViewBag.Tab).Key);
            Assert.True((bool)expenses.ViewBag.CanEdit);
            Assert.IsType<ForbidResult>(await expenses.Create("payment-types", "Çek"));
        }
        finally
        {
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private static void Item(ApplicationDbContext db, LookupKind kind, string code, out LookupItem item) =>
        item = db.LookupItems.AsNoTracking().Single(x => x.Kind == kind && x.Code == code);

    private static ClaimsPrincipal Principal(string role) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "kullanici"), new Claim(ClaimTypes.Role, role)], "test"));

    private static LookupController Controller(ApplicationDbContext db, ILookupService lookups, ClaimsPrincipal user, Func<string, bool> managerCan)
    {
        var controller = new LookupController(lookups, new ExpenseCategoryService(db), new FakePermissions(managerCan));
        var http = new DefaultHttpContext { User = user, RequestServices = new ServiceCollection().BuildServiceProvider() };
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, Stub.For<ITempDataProvider>(_ => new Dictionary<string, object>()));
        return controller;
    }

    private sealed class FakePermissions(Func<string, bool> can) : IPermissionService
    {
        public Task<bool> HasPermissionAsync(string roleName, string permissionKey) => Task.FromResult(can(permissionKey));
        public Task<List<Permission>> GetAllPermissionsAsync() => throw new NotSupportedException();
        public Task<List<RolePermission>> GetRolePermissionsAsync(string roleName) => throw new NotSupportedException();
        public Task SetPermissionAsync(string roleName, string permissionKey, bool isGranted) => throw new NotSupportedException();
        public Task ResetRolePermissionsToDefaultsAsync(string roleName) => throw new NotSupportedException();
        public Task SeedPermissionsAsync() => throw new NotSupportedException();
    }

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}
