using System.Net;
using System.Xml.Linq;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Web.Controllers.Admin;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Heritage KBS-2: SOAP sözleşmesi (KbsSoapContractTests), bildirim kuralları ve günlüğü, toplu/otomatik bildirim; SaaS: otel bazlı
// şifreli bağlantı bilgileri, otel saatiyle bildirim zamanı, Site Ayarları KBS kartı.
public sealed class KbsIntegrationTests
{
    private const string Tc = "10000000146";

    [Theory]
    [InlineData(200, "<R><Basarili>true</Basarili><HataKodu>100</HataKodu></R>", true)]
    [InlineData(200, "<R><Basarili>false</Basarili><HataKodu>108</HataKodu></R>", false)]
    [InlineData(200, "<R><Basarili>true</Basarili><HataKodu>108</HataKodu></R>", false)]
    [InlineData(200, "<html>proxy</html>", false)]
    [InlineData(200, "invalid XML", false)]
    [InlineData(500, "<Fault><faultstring>Test SOAP fault</faultstring></Fault>", false)]
    [InlineData(503, "unavailable", false)]
    public async Task Soap_http_durumu_tek_basina_basari_degildir(int status, string xml, bool expected)
    {
        var handler = new Gateway(_ => new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(xml) });
        var client = new KbsSoapClient(new HttpClient(handler), NullLogger<KbsSoapClient>.Instance);
        var result = await client.SendEntryAsync(10000000000, 999, "synthetic-test-only",
            new ReservationGuest { DocumentType = GuestDocumentType.TurkishIdentity }, "10000000000", "TEST", DateTime.Today);
        Assert.Equal(expected, result.Success);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Soap_zarfi_Heritage_sozlesmesine_uyar_ve_mesajda_kimlik_gizlenir()
    {
        var handler = new Gateway(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<R><Basarili>false</Basarili><Mesaj>TEST-P0001 10000000000 reddedildi</Mesaj></R>")
        });
        var client = new KbsSoapClient(new HttpClient(handler), NullLogger<KbsSoapClient>.Instance);
        var guest = new ReservationGuest
        {
            DocumentType = GuestDocumentType.Passport, FirstName = "Hans", LastName = "Müller", CountryCode = "GERMANY",
            BirthDate = new DateTime(1990, 1, 2), VehiclePlate = "34ABC1"
        };
        var exit = await client.SendExitAsync(12345678901, 123456, "pw", guest, "TEST-P0001", new DateTime(2026, 10, 10, 11, 0, 0));
        Assert.DoesNotContain("TEST-P0001", exit.Message);
        Assert.DoesNotContain("10000000000", exit.Message);
        Assert.Contains("GİZLENDİ", exit.Message);

        await client.SendEntryAsync(12345678901, 123456, "pw", guest, "TEST-P0001", "101", new DateTime(2026, 10, 10, 14, 5, 0));
        var (action, body) = handler.Requests[1];
        Assert.Equal("\"http://tempuri.org/ISrvShsYtkTml/MusteriYabanciGiris\"", action);
        var doc = XDocument.Parse(body);
        string Field(string name) => doc.Descendants().Single(e => e.Name.LocalName == name).Value;
        Assert.Equal(("12345678901", "123456", "pw"), (Field("KullaniciTC"), Field("TssKod"), Field("Sifre")));
        Assert.Equal(("TEST-P0001", "GERMANY", "101", "2026-10-10T14:05:00", "1990-01-02T00:00:00", "34ABC1"),
            (Field("BELGENO"), Field("ULKKOD"), Field("ODANO"), Field("GRSTRH"), Field("DOGUMTARIHI"), Field("PLKNO")));
        Assert.DoesNotContain(doc.Descendants(), e => e.Name.LocalName == "TELNO");
    }

    [Fact]
    public void Otomatik_bildirim_notu()
    {
        Assert.Equal("", KbsAutoNotify.Note(null, KbsOperation.Exit));
        Assert.Equal("", KbsAutoNotify.Note(new KbsBulkResult(2, 0, 2, 0, null), KbsOperation.Exit));
        Assert.Equal(" 2 kişinin KBS çıkışı yapıldı. 1 konaklayan için KBS çıkışı başarısız: Hata",
            KbsAutoNotify.Note(new KbsBulkResult(3, 2, 0, 1, "Hata"), KbsOperation.Exit));
        Assert.Equal(" 1 kişinin KBS girişi yapıldı.", KbsAutoNotify.Note(new KbsBulkResult(1, 1, 0, 0, null), KbsOperation.Entry));
    }

    [Fact]
    public async Task Site_ayarlari_KBS_karti_dogrular_ve_sirlari_korur()
    {
        var store = new MemoryStore();
        SiteSettingsController Create()
        {
            var http = new DefaultHttpContext
            {
                RequestServices = new ServiceCollection().AddSingleton<IKbsSettingsStore>(store).BuildServiceProvider()
            };
            return new SiteSettingsController(null!, null!, null!, null!, null!)
            {
                ControllerContext = new ControllerContext { HttpContext = http },
                TempData = new TempDataDictionary(http, new NoTempData()),
                Url = new NoUrls()
            };
        }

        var c = Create();
        await c.UpdateKbsSettings("12345", Tc, "pw", true, false, "moduller");
        Assert.Equal("KBS tesis kodu 6 rakam olmalıdır.", c.TempData["ErrorMessage"]);
        Assert.Null(store.Saved);

        c = Create();
        await c.UpdateKbsSettings("123456", "12345678901", "pw", true, false, "moduller");
        Assert.Equal("KBS yetkili T.C. kimlik numarası geçerli değil (11 hane).", c.TempData["ErrorMessage"]);

        c = Create();
        await c.UpdateKbsSettings("123 456", null, null, true, true, "moduller");
        Assert.Equal("Yetkili T.C. veya web servis şifresi eksik olduğu için KBS etkinleştirilemedi.", c.TempData["ErrorMessage"]);
        Assert.False(store.Saved!.Enabled);
        Assert.Equal("123456", store.Saved.FacilityCode);

        c = Create();
        var saved = await c.UpdateKbsSettings("123456", Tc, "s3cret", true, true, "moduller");
        Assert.True(store.Saved.IsReady);
        // Eski sekme adı da bölümün kendi adresine döner (07.11.2026).
        Assert.Equal("/Admin/Integrations", Assert.IsType<RedirectResult>(saved).Url);

        // Boş bırakılan yetkili T.C. ve şifre korunur.
        c = Create();
        await c.UpdateKbsSettings("654321", "", "", false, false, "moduller");
        Assert.Equal((false, "654321", Tc, "s3cret"), (store.Saved.Enabled, store.Saved.FacilityCode, store.Saved.AuthorizedIdentity, store.Saved.Password));
        Assert.Equal("KBS ayarları kaydedildi ve entegrasyon kapalı bırakıldı.", c.TempData["SuccessMessage"]);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Bildirim_kurallari_gunluk_toplu_otomatik_ve_otel_ayrimi()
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
            platform.Tenants.AddRange(new Tenant { Id = a, Slug = "kbs2-a", Name = "A", IsActive = true },
                new Tenant { Id = b, Slug = "kbs2-b", Name = "B", IsActive = true });
            await platform.SaveChangesAsync();

            var tenantA = new TestTenant(a, "Asia/Tokyo");
            await using var db = new ApplicationDbContext(options, tenantA);
            var protector = new TenantSensitiveDataProtector(db, protection);
            var store = new TenantKbsSettingsStore(db, protector);
            var soap = new FakeSoap();
            var kbs = new KbsIntegrationService(db, protector, store, soap, tenant: tenantA);
            var guests = new ReservationGuestService(db, protector);

            var room = new Room { Name = "Deniz", RoomCode = "101", Capacity = 3, BasePrice = 1000, IsActive = true };
            db.Rooms.Add(room);
            await db.SaveChangesAsync();
            var res = new Reservation
            {
                RoomId = room.Id, CheckInDate = DateTime.Today, CheckOutDate = DateTime.Today.AddDays(2), GuestName = "Ayşe",
                GuestCount = 2, Status = ReservationStatus.Confirmed, Currency = "TL", TotalPrice = 2000, PaymentMethod = PaymentMethods.Cash
            };
            db.Reservations.Add(res);
            await db.SaveChangesAsync();
            Assert.True((await guests.AddAsync(new ReservationGuestInputDto { ReservationId = res.Id, DocumentType = GuestDocumentType.TurkishIdentity, DocumentNumber = Tc })).Success);
            Assert.True((await guests.AddAsync(new ReservationGuestInputDto
            {
                ReservationId = res.Id, DocumentType = GuestDocumentType.Passport, DocumentNumber = "P1234567", FirstName = "Hans",
                LastName = "Müller", CountryCode = "GERMANY", BirthDate = new DateTime(1990, 1, 2)
            })).Success);
            var ids = await db.ReservationGuests.OrderBy(g => g.Id).Select(g => g.Id).ToListAsync();

            // Yapılandırma yokken: ön koşul geçse de gönderilmez; otomatik bildirim hiç denemez.
            Assert.Equal("KBS entegrasyonu Entegrasyonlar ve Paketim ekranından etkinleştirilmemiş.", (await kbs.SendEntryAsync(ids[0])).Message);
            Assert.Null(await kbs.AutoNotifyOnStatusAsync(res.Id, KbsOperation.Exit));
            Assert.Equal("KBS çıkışı için önce başarılı bir KBS giriş bildirimi gerekir.", (await kbs.SendExitAsync(ids[0])).Message);
            Assert.Empty(soap.Calls);

            // Bilgiler otel bazlı şifreli; başka otel çözemez.
            await store.SaveAsync(new KbsSettings { Enabled = true, FacilityCode = "123456", AuthorizedIdentity = Tc, Password = "s3cret" });
            var row = await db.TenantIntegrationCredentials.AsNoTracking().SingleAsync(c => c.Section == TenantKbsSettingsStore.Section);
            Assert.DoesNotContain("s3cret", row.ProtectedPayload);
            await using (var other = new ApplicationDbContext(options, new TestTenant(b)))
            {
                var otherStore = new TenantKbsSettingsStore(other, new TenantSensitiveDataProtector(other, protection));
                Assert.False((await otherStore.GetAsync()).IsReady);
                other.TenantIntegrationCredentials.Add(new TenantIntegrationCredential { Section = TenantKbsSettingsStore.Section, ProtectedPayload = row.ProtectedPayload });
                await other.SaveChangesAsync();
                var copied = await otherStore.GetAsync();
                Assert.True(copied.Unreadable);
                Assert.False(copied.IsReady);
                var otherKbs = new KbsIntegrationService(other, new TenantSensitiveDataProtector(other, protection), otherStore, soap);
                Assert.Equal("Konaklayan bulunamadı.", (await otherKbs.SendEntryAsync(ids[0])).Message);
            }

            // Otomatik giriş yalnız "otomatik bildirim" açıkken.
            Assert.Null(await kbs.AutoNotifyOnStatusAsync(res.Id, KbsOperation.Entry));

            // Giriş: başarılı → durum, zaman, günlük; rezervasyon "Giriş Yapıldı"; belge çözülmüş, oda kodu ve otel saati gider.
            soap.Next = new KbsServiceResult(true, 100, "Başarılı");
            var before = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo"));
            Assert.True((await kbs.SendEntryAsync(ids[0])).Success);
            var call = soap.Calls.Single();
            Assert.Equal(("Entry", Tc, "101", 123456L, 10000000146L, "s3cret"), (call.Op, call.Document, call.Room, call.Facility, call.Identity, call.Password));
            Assert.InRange(call.At, before.AddSeconds(-5), before.AddMinutes(1));
            db.ChangeTracker.Clear();
            var g0 = await db.ReservationGuests.Include(g => g.Reservation).SingleAsync(g => g.Id == ids[0]);
            Assert.Equal((KbsNotificationStatus.EntrySent, true, ReservationStatus.CheckedIn), (g0.KbsStatus, g0.KbsEntryAt != null, g0.Reservation.Status));

            // Aktif giriş tekrar gönderilmez (atlanır); silinemez.
            Assert.Equal(KbsIntegrationService.SkipCode, (await kbs.SendEntryAsync(ids[0])).ErrorCode);
            Assert.False((await guests.DeleteAsync(ids[0])).Success);

            // Toplu giriş: ilki atlanır, ikincisi başarısız (hata kodu ve mesaj saklanır).
            soap.Next = new KbsServiceResult(false, 107, "Girdi hatası");
            var bulk = await kbs.SendBulkAsync(res.Id, KbsOperation.Entry);
            Assert.Equal(new KbsBulkResult(2, 0, 1, 1, "Girdi hatası"), bulk);
            db.ChangeTracker.Clear();
            var g1 = await db.ReservationGuests.AsNoTracking().SingleAsync(g => g.Id == ids[1]);
            Assert.Equal((KbsNotificationStatus.Error, 107, "Girdi hatası", (DateTime?)null), (g1.KbsStatus, g1.KbsLastErrorCode, g1.KbsLastMessage, g1.KbsEntryAt));
            Assert.Equal("Passport", soap.Calls[^1].DocType);

            // Güncelleme: giriş durumunu değiştirmez; giriş saati otel saatine çevrilip gider.
            soap.Next = new KbsServiceResult(true, 100, "Başarılı");
            Assert.True((await kbs.SendUpdateAsync(ids[0])).Success);
            Assert.Equal("Update", soap.Calls[^1].Op);
            Assert.Equal(KbsIntegrationService.SkipCode, (await kbs.SendUpdateAsync(ids[1])).ErrorCode);

            // Çıkış başarısız: giriş korunur; otomatik çıkış (KBS açık) yeniden dener ve başarır.
            soap.Next = new KbsServiceResult(false, null, "KBS servisine bağlanılamadı.");
            Assert.False((await kbs.SendExitAsync(ids[0])).Success);
            db.ChangeTracker.Clear();
            Assert.Equal(KbsNotificationStatus.EntrySent, (await db.ReservationGuests.AsNoTracking().SingleAsync(g => g.Id == ids[0])).KbsStatus);
            soap.Next = new KbsServiceResult(true, 100, "Başarılı");
            Assert.Equal(new KbsBulkResult(2, 1, 1, 0, null), await kbs.AutoNotifyOnStatusAsync(res.Id, KbsOperation.Exit));
            db.ChangeTracker.Clear();
            Assert.Equal(KbsNotificationStatus.ExitSent, (await db.ReservationGuests.AsNoTracking().SingleAsync(g => g.Id == ids[0])).KbsStatus);
            Assert.True((await guests.DeleteAsync(ids[0])).Success);

            // Günlük: her deneme (yapılandırma ve ön koşul reddi hariç) yazıldı; ikinci konaklayanın son denemesi başarısız giriş.
            Assert.Equal(new[] { "Entry" }, await db.KbsNotificationLogs.Select(l => l.Operation).ToListAsync());
            var dto = (await guests.GetByReservationAsync(res.Id)).Single();
            Assert.Equal(("Entry", (bool?)false), (dto.LastKbsOperation, dto.LastKbsSuccess));

            // Otomatik giriş açıkken: rezervasyon girişinde bildirilmemiş konaklayanlar gönderilir.
            await store.SaveAsync(new KbsSettings { Enabled = true, AutoNotify = true, FacilityCode = "123456", AuthorizedIdentity = Tc, Password = "s3cret" });
            Assert.Equal(new KbsBulkResult(1, 1, 0, 0, null), await kbs.AutoNotifyOnStatusAsync(res.Id, KbsOperation.Entry));
        }
        finally
        {
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private sealed class FakeSoap : IKbsSoapClient
    {
        public KbsServiceResult Next { get; set; } = new(true, 100, "Başarılı");
        public List<(string Op, string Document, string? Room, long Facility, long Identity, string Password, DateTime At, string DocType)> Calls { get; } = [];

        private Task<KbsServiceResult> Record(string op, long identity, long facility, string password, ReservationGuest guest,
            string document, string? room, DateTime at)
        {
            Calls.Add((op, document, room, facility, identity, password, at, guest.DocumentType.ToString()));
            return Task.FromResult(Next);
        }

        public Task<KbsServiceResult> SendEntryAsync(long authorizedIdentity, long facilityCode, string password, ReservationGuest guest,
            string documentNumber, string roomNumber, DateTime entryAt, CancellationToken cancellationToken = default) =>
            Record("Entry", authorizedIdentity, facilityCode, password, guest, documentNumber, roomNumber, entryAt);

        public Task<KbsServiceResult> SendExitAsync(long authorizedIdentity, long facilityCode, string password, ReservationGuest guest,
            string documentNumber, DateTime exitAt, CancellationToken cancellationToken = default) =>
            Record("Exit", authorizedIdentity, facilityCode, password, guest, documentNumber, null, exitAt);

        public Task<KbsServiceResult> SendUpdateAsync(long authorizedIdentity, long facilityCode, string password, ReservationGuest guest,
            string documentNumber, string roomNumber, DateTime entryAt, CancellationToken cancellationToken = default) =>
            Record("Update", authorizedIdentity, facilityCode, password, guest, documentNumber, roomNumber, entryAt);
    }

    private sealed class Gateway(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(string? Action, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Headers.TryGetValues("SOAPAction", out var v) ? v.Single() : null,
                await request.Content!.ReadAsStringAsync(cancellationToken)));
            return respond(request);
        }
    }

    private sealed class MemoryStore : IKbsSettingsStore
    {
        public KbsSettings? Saved { get; private set; }
        public Task<KbsSettings> GetAsync(CancellationToken ct = default) => Task.FromResult(Saved ?? new KbsSettings());
        public Task SaveAsync(KbsSettings settings, CancellationToken ct = default)
        {
            Saved = settings;
            return Task.CompletedTask;
        }
    }

    private sealed class NoUrls : Microsoft.AspNetCore.Mvc.IUrlHelper
    {
        public ActionContext ActionContext { get; } = new();
        public string? Action(Microsoft.AspNetCore.Mvc.Routing.UrlActionContext actionContext) => "/";
        public string? Content(string? contentPath) => contentPath;
        public bool IsLocalUrl(string? url) => true;
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(Microsoft.AspNetCore.Mvc.Routing.UrlRouteContext routeContext) => "/";
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed record TestTenant(Guid Id, string TimeZoneId = "Europe/Istanbul") : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test", TimeZoneId);
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}
