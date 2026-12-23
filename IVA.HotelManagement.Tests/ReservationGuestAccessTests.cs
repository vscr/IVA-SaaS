using System.Security.Claims;
using System.Text.Json;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Controllers;
using IVA.HotelManagement.Web.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;
using Stub = IVA.HotelManagement.Tests.NotificationDeliveryTests.Stub;

namespace IVA.HotelManagement.Tests;

// A1: the public booking form binds guest fields only; price, source, override and group id are server-derived.
// A2: confirmation, PDF and payment pages need the reservation's guest token (?t=) or a staff session.
public sealed class ReservationGuestAccessTests
{
    private static readonly Guid A = SingleTenantCompatibility.TenantId;
    private static readonly Guid B = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");

    // ---------- AT-A2-1 ----------
    [Theory]
    [InlineData(null, "abc", false)]
    [InlineData("", "abc", false)]
    [InlineData("abc", null, false)]
    [InlineData("abc", "", false)]
    [InlineData("abc", "abd", false)]
    [InlineData("abc", "abcd", false)]
    [InlineData("abc", "ABC", false)]
    [InlineData("abc", "abc", true)]
    public void MatchesOnlyTheExactStoredToken(string? stored, string? provided, bool expected) =>
        Assert.Equal(expected, GuestAccessTokens.Matches(stored, provided));

    [Fact]
    public void OverlongTokensNeverMatchAndCreatedTokensAreUrlSafe()
    {
        var huge = new string('a', 129);
        Assert.False(GuestAccessTokens.Matches(huge, huge)); // provided length > 128 is refused even if equal
        Assert.True(GuestAccessTokens.Matches(new string('a', 128), new string('a', 128)));
        var token = GuestAccessTokens.Create();
        Assert.Equal(43, token.Length);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", token);
        Assert.NotEqual(token, GuestAccessTokens.Create());
        Assert.Equal("?t=" + token, GuestAccessTokens.Query(token));
        Assert.Equal("", GuestAccessTokens.Query(null));
    }

    // ---------- AT-A2-2 ----------
    [Fact]
    public async Task ConfirmationOpensOnlyWithItsOwnToken()
    {
        await using var db = Db(Memory());
        var (first, second) = (await Booking(db), await Booking(db));
        var controller = Controller(db);

        Assert.IsType<NotFoundResult>(await controller.Confirmation(first.Id));
        Assert.IsType<NotFoundResult>(await controller.Confirmation(first.Id, ""));
        Assert.IsType<NotFoundResult>(await controller.Confirmation(first.Id, first.GuestAccessToken![..^1] + "x"));
        Assert.IsType<NotFoundResult>(await controller.Confirmation(first.Id, second.GuestAccessToken));
        Assert.IsType<NotFoundResult>(await controller.Confirmation(999_999, first.GuestAccessToken));

        var ok = Controller(db);
        Assert.IsType<ViewResult>(await ok.Confirmation(first.Id, first.GuestAccessToken));
        Assert.Equal("no-referrer", ok.Response.Headers["Referrer-Policy"].ToString());
        Assert.Equal("no-cache, no-store", ok.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task ForeignTenantReservationIsNotFoundEvenWithItsToken()
    {
        var options = Memory();
        await using var dbB = Db(options, B);
        var foreign = await Booking(dbB);
        await using var dbA = Db(options, A);
        Assert.IsType<NotFoundResult>(await Controller(dbA).Confirmation(foreign.Id, foreign.GuestAccessToken));
        Assert.IsType<NotFoundResult>(await Controller(dbA, Staff("Admin")).Confirmation(foreign.Id));
    }

    // ---------- AT-A2-3 ----------
    [Fact]
    public async Task GroupConfirmationListsOnlyTheGroupRooms()
    {
        await using var db = Db(Memory());
        var token = GuestAccessTokens.Create();
        var g1 = await Booking(db, "GRP-AAAA1111", token, 1000);
        var g2 = await Booking(db, "GRP-AAAA1111", token, 1500);
        var outsider = await Booking(db, price: 7000);                           // same hotel, not in the group
        var impostor = await Booking(db, "GRP-AAAA1111", price: 9000);           // same group key, different token
        var controller = Controller(db);

        var view = Assert.IsType<ViewResult>(await controller.Confirmation(g1.Id, token));

        var listed = ((List<ReservationConfirmDto>)controller.ViewBag.AllConfirmations).Select(c => c.ReservationId).Order().ToList();
        Assert.Equal(new[] { g1.Id, g2.Id }.Order(), listed);
        Assert.DoesNotContain(outsider.Id, listed);
        Assert.DoesNotContain(impostor.Id, listed);
        Assert.Equal(2500m, (decimal)controller.ViewBag.TotalPrice);
        Assert.True((bool)controller.ViewBag.IsMultiRoom);
        // The group token opens the other room too, but not the outsider.
        Assert.IsType<ViewResult>(await Controller(db).Confirmation(g2.Id, token));
        Assert.IsType<NotFoundResult>(await Controller(db).Confirmation(outsider.Id, token));
        // No extraIds parameter exists any more; ids can no longer travel in the URL.
        Assert.DoesNotContain(typeof(ReservationController).GetMethod(nameof(ReservationController.Confirmation))!.GetParameters(), p => p.Name == "extraIds");
    }

    // ---------- AT-A2-4 ----------
    [Fact]
    public async Task PdfNeedsTokenOrStaffSession()
    {
        await using var db = Db(Memory());
        var booking = await Booking(db);
        var other = await Booking(db);

        Assert.IsType<NotFoundResult>(await Controller(db).ConfirmationPdf(booking.Id));
        Assert.IsType<NotFoundResult>(await Controller(db).ConfirmationPdf(booking.Id, other.GuestAccessToken));
        Assert.IsType<NotFoundResult>(await Controller(db, Authenticated()).ConfirmationPdf(booking.Id)); // signed in, no staff role
        var guest = Controller(db);
        Assert.IsType<FileContentResult>(await guest.ConfirmationPdf(booking.Id, booking.GuestAccessToken));
        Assert.Equal("no-cache, no-store", guest.Response.Headers.CacheControl.ToString());
        foreach (var role in new[] { "Admin", "Manager", "Staff" })
            Assert.IsType<FileContentResult>(await Controller(db, Staff(role)).ConfirmationPdf(booking.Id));
    }

    [Fact]
    public async Task CheckoutNeedsTokenOrStaffSession()
    {
        await using var db = Db(Memory());
        var booking = await Booking(db);
        var other = await Booking(db);
        var reservations = Website(db);
        var payments = new PaymentStub();

        foreach (var token in new[] { null, "wrong", other.GuestAccessToken })
        {
            Assert.IsType<NotFoundResult>(await Payment(payments).Checkout(booking.Id, token, reservations));
            Assert.IsType<NotFoundResult>(await Payment(payments).CheckoutStart(booking.Id, token, reservations));
        }
        Assert.Equal((0, 0), (payments.Starts, payments.Quotes));

        // GET yalnız özeti gösterir (Heritage CheckoutSummary); sağlayıcı oturumu açılmaz. Geri bağlantı belirteci taşır.
        var guest = Payment(payments);
        var summary = Assert.IsType<ViewResult>(await guest.Checkout(booking.Id, booking.GuestAccessToken, reservations, "deposit"));
        Assert.Equal("CheckoutSummary", summary.ViewName);
        var model = Assert.IsType<PaymentCheckoutSummaryViewModel>(summary.Model);
        Assert.Equal($"/tr/Reservation/Confirmation/{booking.Id}?t={booking.GuestAccessToken}", model.ConfirmationUrl);
        Assert.Equal(("deposit", 0), (payments.LastMode, payments.Starts));
        Assert.Equal("no-referrer", guest.Response.Headers["Referrer-Policy"].ToString());

        // POST başlatır; personel oturumu belirteçsiz de görebilir.
        Assert.Equal("Checkout", Assert.IsType<ViewResult>(await Payment(payments).CheckoutStart(booking.Id, booking.GuestAccessToken, reservations)).ViewName);
        Assert.IsType<ViewResult>(await Payment(payments, Staff("Staff")).CheckoutStart(booking.Id, null, reservations, "bogus"));
        Assert.Equal(("full", 2), (payments.LastMode, payments.Starts));

        // Başarısız başlatma özet sayfasında hatayla kalır (kapora bağlantısı tam ödemeye dönüşmez).
        payments.Fail = true;
        var failed = Assert.IsType<ViewResult>(await Payment(payments).CheckoutStart(booking.Id, booking.GuestAccessToken, reservations, "deposit"));
        Assert.Equal("CheckoutSummary", failed.ViewName);
        Assert.Equal("fail", Assert.IsType<PaymentCheckoutSummaryViewModel>(failed.Model).ErrorMessage);
        Assert.Equal("deposit", payments.LastMode);
    }

    // Tasarım T2c: takip sayfası belirteçle açılır; sorgu yalnız eşleşmede belirteçli takip adresine yönlendirir,
    // eşleşmeyince hangi alanın yanlış olduğunu söylemez; bilinmeyen belirteçle iptal 404.
    [Fact]
    public async Task TrackPageUsesGuestTokenAndLookupRedirects()
    {
        await using var db = Db(Memory());
        var booking = await Booking(db);
        var tracking = new ReservationTrackingService(db, Website(db), new NotificationOutboxService(db),
            Stub.For<IEmailService>(_ => Task.FromResult(false)), Stub.For<IMailConfigurationService>(_ => Task.FromResult(new SmtpSettings())),
            Stub.For<ISiteSettingService>(_ => Task.FromResult(new Dictionary<string, string?>())),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ReservationTrackingService>.Instance);
        booking.GuestEmail = "guest@example.com";
        await db.SaveChangesAsync();

        Assert.Null(Assert.IsType<ViewResult>(await Controller(db, tracking: tracking).Track()).Model);
        var missing = Controller(db, tracking: tracking);
        Assert.Null(Assert.IsType<ViewResult>(await missing.Track("wrong")).Model);
        Assert.Equal("not_found", missing.TempData["TrackError"]);
        var guest = Controller(db, tracking: tracking);
        var page = Assert.IsType<ViewResult>(await guest.Track(booking.GuestAccessToken));
        Assert.Equal(booking.Id, Assert.IsType<ReservationTrackingDto>(page.Model).ReservationId);
        Assert.Equal("no-referrer", guest.Response.Headers["Referrer-Policy"].ToString());

        var found = Assert.IsType<RedirectResult>(await Controller(db, tracking: tracking).TrackLookup($"#RES-{booking.Id:D5}", "GUEST@example.com"));
        Assert.Equal($"/Reservation/Track?t={booking.GuestAccessToken}", found.Url);
        var failed = Controller(db, tracking: tracking);
        Assert.Equal("/Reservation/Track", Assert.IsType<RedirectResult>(await failed.TrackLookup(booking.Id.ToString(), "nobody@example.com")).Url);
        Assert.Equal("lookup_failed", failed.TempData["TrackError"]);

        Assert.IsType<NotFoundResult>(await Controller(db, tracking: tracking).TrackCancelRequest("wrong", null));
        var cancel = Controller(db, tracking: tracking);
        Assert.Equal($"/Reservation/Track?t={booking.GuestAccessToken}",
            Assert.IsType<RedirectResult>(await cancel.TrackCancelRequest(booking.GuestAccessToken, "x")).Url);
        Assert.Equal("cancel_requested", cancel.TempData["TrackSuccess"]); // Booking() onaylı kayıt: talep
    }

    // ---------- AT-A1-1 ----------
    [Fact]
    public void PublicFormModelCannotBindPrivilegedFields()
    {
        var bindable = typeof(PublicReservationRequest).GetProperties().Where(p => p.CanWrite).Select(p => p.Name).ToList();
        foreach (var privileged in new[] { "TotalPrice", "TotalPriceOverride", "IsAdminOverride", "Source", "ExternalId", "BasePrice", "Status", "PaidAmount",
                     "TermsAcceptedAt", "TermsLanguage", "PolicyGuestCount" })
            Assert.DoesNotContain(privileged, bindable);
        // Sihirbaz hizmetin seçildiği odayı da gönderir; fiyat alanı yok (sunucu veritabanından çözer).
        var extra = typeof(PublicExtraServiceSelection).GetProperties().Select(p => p.Name).ToList();
        Assert.Equal(new[] { "ExtraServiceId", "RoomId" }, extra);
    }

    [Fact]
    public async Task PublicCreateUsesServerPriceSourceAndDbExtraPrices()
    {
        await using var db = Db(Memory());
        var room = await Room(db);
        var service = new ExtraService { Name = "Kahvaltı", PricingType = ExtraServicePricingType.PerPersonPerNight, IsActive = true };
        db.ExtraServices.Add(service);
        await db.SaveChangesAsync();
        db.RoomExtraServices.Add(new RoomExtraService { RoomId = room.Id, ExtraServiceId = service.Id, Price = 150 });
        await db.SaveChangesAsync();
        var checkIn = DateTime.Today.AddDays(10);
        var request = Request(room.Id, checkIn);
        request.SelectedExtraServices[service.Id.ToString()] = new PublicExtraServiceSelection { ExtraServiceId = service.Id };

        var json = await Json(Controller(db, modules: [ModuleKeys.ExtraServices]).Create(request));

        Assert.True(json.GetProperty("success").GetBoolean(), json.ToString());
        var saved = await db.Reservations.Include(r => r.ExtraServices).SingleAsync();
        var roomPrice = await new RoomPricingService(new RoomPricingRepository(db), new RoomRepository(db))
            .CalculateTotalPriceAsync(room.Id, checkIn, checkIn.AddDays(2), 2);
        Assert.Equal(roomPrice + 150m * 2 * 2, saved.TotalPrice);
        Assert.Equal(ReservationSources.Direct, saved.Source);
        Assert.Null(saved.ExternalId);
        Assert.Equal(ReservationStatus.Pending, saved.Status);
        var extra = Assert.Single(saved.ExtraServices);
        Assert.Equal(150m, extra.Price);
        Assert.Equal(600m, extra.TotalAmount);
        Assert.Equal($"/Reservation/Confirmation/{saved.Id}?t={saved.GuestAccessToken}", json.GetProperty("redirectUrl").GetString());
    }

    // ---------- AT-A1-2 ----------
    // Heritage sihirbazı: odaya atanmamış, başka otelin ya da hiç olmayan hizmet sessizce düşürülmez; kayıt yapılmaz ve
    // sihirbaz güncel listeyi alsın diye ExtraServiceUnavailable döner.
    [Fact]
    public async Task UnassignedAndForeignExtraServicesAreRejected()
    {
        var options = Memory();
        await using var dbB = Db(options, B);
        var foreignRoom = await Room(dbB);
        var foreignService = new ExtraService { Name = "B hizmeti", PricingType = ExtraServicePricingType.FixedPerReservation, IsActive = true };
        dbB.ExtraServices.Add(foreignService);
        await dbB.SaveChangesAsync();
        dbB.RoomExtraServices.Add(new RoomExtraService { RoomId = foreignRoom.Id, ExtraServiceId = foreignService.Id, Price = 500 });
        await dbB.SaveChangesAsync();

        await using var db = Db(options, A);
        var room = await Room(db);
        var otherRoom = await Room(db);
        var unassigned = new ExtraService { Name = "Başka odanın", PricingType = ExtraServicePricingType.FixedPerReservation, IsActive = true };
        db.ExtraServices.Add(unassigned);
        await db.SaveChangesAsync();
        db.RoomExtraServices.Add(new RoomExtraService { RoomId = otherRoom.Id, ExtraServiceId = unassigned.Id, Price = 400 });
        await db.SaveChangesAsync();
        var checkIn = DateTime.Today.AddDays(12);
        foreach (var serviceId in new[] { unassigned.Id, foreignService.Id, 987_654 })
        {
            var request = Request(room.Id, checkIn);
            request.SelectedExtraServices["0"] = new PublicExtraServiceSelection { ExtraServiceId = serviceId };

            var json = await Json(Controller(db, modules: [ModuleKeys.ExtraServices]).Create(request));

            Assert.False(json.GetProperty("success").GetBoolean(), json.ToString());
            Assert.Equal("ExtraServiceUnavailable", json.GetProperty("code").GetString());
        }
        Assert.False(await db.Reservations.AnyAsync());

        // Seçilmemiş bir odaya ait hizmet seçimi de başka odaya kaymaz.
        var wrongRoom = Request(room.Id, checkIn);
        wrongRoom.SelectedExtraServices["0"] = new PublicExtraServiceSelection { ExtraServiceId = unassigned.Id, RoomId = otherRoom.Id };
        var rejected = await Json(Controller(db, modules: [ModuleKeys.ExtraServices]).Create(wrongRoom));
        Assert.False(rejected.GetProperty("success").GetBoolean(), rejected.ToString());
        Assert.False(await db.Reservations.AnyAsync());
    }

    // Heritage koşul onayı: onaysız ya da eski sürümle kayıt yapılmaz; kabul edilen sürüm, an ve dil kayda dondurulur.
    [Fact]
    public async Task PublicCreateRequiresCurrentTermsAndFreezesConsent()
    {
        await using var db = Db(Memory());
        var room = await Room(db);
        var checkIn = DateTime.Today.AddDays(14);

        var unaccepted = Request(room.Id, checkIn);
        unaccepted.AcceptTerms = false;
        var json = await Json(Controller(db).Create(unaccepted));
        Assert.False(json.GetProperty("success").GetBoolean());
        Assert.True(json.GetProperty("errors").TryGetProperty("AcceptTerms", out _));

        var stale = Request(room.Id, checkIn);
        stale.TermsVersion = "v1-eskisurum";
        json = await Json(Controller(db).Create(stale));
        Assert.Equal("TermsChanged", json.GetProperty("code").GetString());
        Assert.False(await db.Reservations.AnyAsync());

        json = await Json(Controller(db).Create(Request(room.Id, checkIn)));
        Assert.True(json.GetProperty("success").GetBoolean(), json.ToString());
        var saved = await db.Reservations.SingleAsync();
        Assert.Equal(LegalConsent.NoDocuments, saved.TermsVersion);
        Assert.Equal("tr", saved.TermsLanguage);
        Assert.NotNull(saved.TermsAcceptedAt);

        // Panel rezervasyon detayı (tasarım T3a) onay anını, dilini ve sürümünü gösterir.
        var detail = await Website(db).GetConfirmationAsync(saved.Id);
        Assert.Equal(saved.TermsAcceptedAt, detail!.TermsAcceptedAt);
        Assert.Equal(LegalConsent.NoDocuments, detail.TermsVersion);
        Assert.Equal("tr", detail.TermsLanguage);
    }

    // Misafirin gördüğü toplam kayıttakinden farklıysa kayıt yapılmaz; güncel tutar onaylatılır.
    [Fact]
    public async Task PublicCreateRejectsStaleExpectedTotal()
    {
        await using var db = Db(Memory());
        var room = await Room(db);
        var checkIn = DateTime.Today.AddDays(16);
        var request = Request(room.Id, checkIn);
        request.ExpectedTotal = 1m;

        var json = await Json(Controller(db).Create(request));

        Assert.Equal("PriceChanged", json.GetProperty("code").GetString());
        Assert.Equal(2000m, json.GetProperty("total").GetDecimal());
        Assert.False(await db.Reservations.AnyAsync());

        request.ExpectedTotal = 2000m;
        json = await Json(Controller(db).Create(request));
        Assert.True(json.GetProperty("success").GetBoolean(), json.ToString());
    }

    // Serbest çoklu oda: kişi dağılımı misafirin; oda kümesi ve toplamlar tutmazsa kayıt yapılmaz.
    [Fact]
    public async Task PublicCreateKeepsGuestRoomDistributionAndRejectsInconsistentOnes()
    {
        await using var db = Db(Memory());
        var first = await Room(db);
        var second = await Room(db);
        var checkIn = DateTime.Today.AddDays(20);
        PublicReservationRequest Group(params (int Room, int Adults, int Children)[] rooms)
        {
            var request = Request(first.Id, checkIn);
            request.AdditionalRoomIds = [second.Id];
            request.GuestCount = 5;
            request.RoomSelections = rooms.Select((r, i) => (i, r)).ToDictionary(x => x.i.ToString(),
                x => new PublicRoomSelection { RoomId = x.r.Room, GuestCount = x.r.Adults, ChildCount = x.r.Children });
            return request;
        }

        foreach (var invalid in new[]
                 {
                     Group((first.Id, 3, 0)),                    // oda eksik
                     Group((first.Id, 3, 0), (first.Id, 2, 0)),  // aynı oda iki kez
                     Group((first.Id, 3, 0), (second.Id, 1, 0)), // toplam tutmuyor
                     Group((first.Id, 5, 0), (second.Id, 0, 0)), // kapasite aşımı, odada yetişkin yok
                 })
        {
            var rejected = await Json(Controller(db).Create(invalid));
            Assert.False(rejected.GetProperty("success").GetBoolean(), rejected.ToString());
        }
        Assert.False(await db.Reservations.AnyAsync());

        var json = await Json(Controller(db).Create(Group((second.Id, 1, 0), (first.Id, 4, 0))));

        Assert.True(json.GetProperty("success").GetBoolean(), json.ToString());
        var saved = await db.Reservations.ToListAsync();
        Assert.Equal(2, saved.Count);
        Assert.Equal(4, saved.Single(r => r.RoomId == first.Id).GuestCount);
        Assert.Equal(1, saved.Single(r => r.RoomId == second.Id).GuestCount);
        Assert.Equal(saved[0].ExternalId, saved[1].ExternalId);
    }

    // Gün gün döküm teklifteki oda bedeline kuruşu kuruşuna eşittir.
    [Fact]
    public async Task QuoteNightlyPricesAddUpToRoomPrice()
    {
        await using var db = Db(Memory());
        var room = await Room(db);
        var checkIn = DateTime.Today.AddDays(24);
        var request = Request(room.Id, checkIn);
        request.CheckOutDate = checkIn.AddDays(3);

        var json = await Json(Controller(db).Quote(request));

        Assert.True(json.GetProperty("success").GetBoolean(), json.ToString());
        var line = json.GetProperty("rooms")[0];
        var nightly = line.GetProperty("nightly").EnumerateArray().ToList();
        Assert.Equal(3, nightly.Count);
        Assert.Equal(checkIn.ToString("yyyy-MM-dd"), nightly[0].GetProperty("date").GetString());
        Assert.Equal(line.GetProperty("roomPrice").GetDecimal(), nightly.Sum(n => n.GetProperty("price").GetDecimal()));
    }

    // Otelde ödeme otelin ayarına bağlıdır; varsayılan kapalı.
    [Theory]
    [InlineData(null, false)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public async Task PayAtHotelFollowsHotelSetting(string? setting, bool allowed)
    {
        await using var db = Db(Memory());
        var room = await Room(db);
        var request = Request(room.Id, DateTime.Today.AddDays(28));
        request.PaymentMethod = PaymentMethods.PayAtHotel;
        var settings = new Dictionary<string, string?> { [PaymentMethods.PayAtHotelSettingKey] = setting };

        var json = await Json(Controller(db, settings: settings).Create(request));

        Assert.Equal(allowed, json.GetProperty("success").GetBoolean());
        Assert.Equal(allowed, await db.Reservations.AnyAsync(r => r.PaymentMethod == PaymentMethods.PayAtHotel));
        Assert.Equal(allowed, await db.Reservations.AnyAsync());
    }

    // Havale ve Western Union, misafirin ödeyeceği hesap girilmeden kabul edilmez; süresi işleyen ama ödenemeyen rezervasyon açılmaz.
    [Theory]
    [InlineData(PaymentMethods.BankTransfer, null, null, false)]
    [InlineData(PaymentMethods.BankTransfer, "   ", null, false)]
    [InlineData(PaymentMethods.BankTransfer, "TR00", null, true)]
    [InlineData(PaymentMethods.WesternUnion, "TR00", null, false)]
    [InlineData(PaymentMethods.WesternUnion, null, "Alıcı", true)]
    public async Task OfflineMethodNeedsItsPaymentDetails(string method, string? iban, string? receiver, bool allowed)
    {
        await using var db = Db(Memory());
        var room = await Room(db);
        var request = Request(room.Id, DateTime.Today.AddDays(28));
        request.PaymentMethod = method;
        var settings = new Dictionary<string, string?> { ["payment_bank_iban"] = iban, ["payment_wu_receiver_name"] = receiver };

        var json = await Json(Controller(db, settings: settings).Create(request));

        Assert.Equal(allowed, json.GetProperty("success").GetBoolean());
        Assert.Equal(allowed, await db.Reservations.AnyAsync());
    }

    // ---------- helpers ----------
    private static PublicReservationRequest Request(int roomId, DateTime checkIn) => new()
    {
        RoomId = roomId, CheckInDate = checkIn, CheckOutDate = checkIn.AddDays(2), GuestName = "Test Misafir",
        GuestPhone = "05551234567", GuestEmail = "guest@example.com", GuestCount = 2,
        AcceptTerms = true, TermsVersion = LegalConsent.NoDocuments // yayında yasal sayfa yok
    };

    private static async Task<JsonElement> Json(Task<IActionResult> action)
    {
        var result = Assert.IsType<JsonResult>(await action);
        return JsonSerializer.SerializeToElement(result.Value);
    }

    private static DbContextOptions<ApplicationDbContext> Memory() => new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    private static ApplicationDbContext Db(DbContextOptions<ApplicationDbContext> options, Guid? tenant = null) => new(options, new Context(tenant ?? A));
    private sealed record Context(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }

    private static async Task<Room> Room(ApplicationDbContext db)
    {
        var room = new Room { Name = "Oda", RoomCode = Guid.NewGuid().ToString("N")[..8], Capacity = 4, BasePrice = 1000, IsActive = true };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        return room;
    }

    private static async Task<Reservation> Booking(ApplicationDbContext db, string? group = null, string? token = null, decimal price = 1000)
    {
        var reservation = new Reservation
        {
            Room = new Room { Name = "Oda", RoomCode = Guid.NewGuid().ToString("N")[..8], Capacity = 4, BasePrice = 1000 },
            GuestName = "Misafir", GuestCount = 2, TotalPrice = price, Currency = "TL", ExternalId = group, GuestAccessToken = token,
            CheckInDate = DateTime.Today.AddDays(5), CheckOutDate = DateTime.Today.AddDays(7), Status = ReservationStatus.Confirmed
        };
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();
        Assert.False(string.IsNullOrEmpty(reservation.GuestAccessToken)); // assigned on SaveChanges when not set
        return reservation;
    }

    private static ClaimsPrincipal Anonymous() => new(new ClaimsIdentity());
    private static ClaimsPrincipal Authenticated() => new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "someone")], "Test"));
    private static ClaimsPrincipal Staff(string role) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "staff"), new Claim(ClaimTypes.Role, role)], "Test"));

    private static TenantMemoryCache Cache(ApplicationDbContext db) => new(new MemoryCache(new MemoryCacheOptions()), new Context(db.CurrentTenantId));

    private static ReservationService Website(ApplicationDbContext db)
    {
        var rooms = new RoomRepository(db);
        var cache = Cache(db);
        return new ReservationService(new ReservationRepository(db), rooms, new RoomPricingService(new RoomPricingRepository(db), rooms),
            new BlockedDateService(db, cache), new Translator(), new ExtraServiceService(db), cache, db);
    }

    private static ReservationController Controller(ApplicationDbContext db, ClaimsPrincipal? user = null, string[]? modules = null,
        IReservationTrackingService? tracking = null, Dictionary<string, string?>? settings = null)
    {
        var enabled = modules ?? [];
        var rooms = new RoomRepository(db);
        var controller = new ReservationController(
            Website(db),
            Stub.For<IRoomService>(m => m.Name == nameof(IRoomService.GetRoomDetailAsync)
                ? Task.FromResult<RoomDetailDto?>(new RoomDetailDto { Capacity = 4, BaseGuestCount = 2, MaxChildren = 2, IsActive = true })
                : throw new InvalidOperationException("Room service not expected: " + m.Name)),
            new RoomPricingService(new RoomPricingRepository(db), rooms),
            Stub.For<IReservationNotificationService>(_ => Task.CompletedTask),
            Stub.For<ISiteSettingService>(_ => Task.FromResult(settings ?? new Dictionary<string, string?> { ["payment_bank_iban"] = "TR000000000000000000000000" })),
            new Translator(),
            Stub.For<IReservationPdfService>(_ => Task.FromResult<byte[]?>([0x25, 0x50, 0x44, 0x46])),
            new ExtraServiceService(db),
            Stub.For<ICalendarService>(m => throw new InvalidOperationException("Calendar not expected: " + m.Name)),
            new Modules(enabled),
            tracking: tracking);
        var http = new DefaultHttpContext { User = user ?? Anonymous() };
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new NoTempData());
        controller.Url = new FakeUrl();
        return controller;
    }

    private static PaymentController Payment(PaymentStub payments, ClaimsPrincipal? user = null)
    {
        var controller = new PaymentController(payments, Stub.For<IOnlinePaymentAvailability>(_ => Task.FromResult(true)));
        var http = new DefaultHttpContext { User = user ?? Anonymous() };
        http.Request.Scheme = "http";
        http.Request.Host = new HostString("defnevilla.localhost");
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, new NoTempData());
        return controller;
    }

    private sealed class Modules(string[] enabled) : IModuleService
    {
        public Task<bool> IsEnabledAsync(string key) => Task.FromResult(enabled.Contains(key));
        public Task<Dictionary<string, bool>> GetModuleStatesAsync() => Task.FromResult(new Dictionary<string, bool>());
    }

    private sealed class PaymentStub : IPaymentManagementService
    {
        public int Starts;
        public int Quotes;
        public string? LastMode;
        public bool Fail;
        public Task<PaymentInitResultDto> StartPaymentAsync(int reservationId, string baseUrl, string ipAddress, string lang, string mode = "full", decimal? customAmount = null, string currency = "TRY")
        {
            Starts++;
            LastMode = mode;
            return Task.FromResult(new PaymentInitResultDto { Success = !Fail, CheckoutFormContent = "<form></form>", ErrorMessage = Fail ? "fail" : null });
        }
        public Task<PaymentQuoteDto> QuotePaymentAsync(int reservationId, string mode = "full", decimal? customAmount = null, string currency = "TRY")
        {
            Quotes++;
            LastMode = mode;
            return Task.FromResult(new PaymentQuoteDto { Success = true, ReservationId = reservationId, Kind = mode, ChargeAmount = 100 });
        }
        public Task<(bool Success, string? ErrorMessage, int ReservationId, string? AccessToken)> CompletePaymentAsync(string token, string conversationId) => throw new NotSupportedException();
        public Task<(bool Success, string? ErrorMessage)> ReconcileReviewRequiredAsync(int paymentId, int reservationId, string actor) => throw new NotSupportedException();
        public Task<PaymentRefundResultDto> RefundPaymentAsync(PaymentRefundRequestDto request) => throw new NotSupportedException();
        public Task<(bool Success, string? ErrorMessage, decimal RefundedTotal)> RefundAllForReservationAsync(
            int reservationId, string ipAddress, bool wholeGroup = false, string? actor = null) => throw new NotSupportedException();
        public Task<(bool Success, string? ErrorMessage)> ResolveRefundAsync(int refundId, bool refundApplied, string resolvedBy) => throw new NotSupportedException();
        public Task<IReadOnlyList<PaymentRefundListDto>> GetRefundHistoryAsync(int reservationId) => throw new NotSupportedException();
        public Task<IReadOnlyList<PaymentRecordDto>> GetPaymentsAsync(int reservationId) => throw new NotSupportedException();
    }

    private sealed class FakeUrl : IUrlHelper
    {
        public ActionContext ActionContext { get; } = new();
        public string? Action(UrlActionContext context)
        {
            var values = new RouteValueDictionary(context.Values);
            var path = $"/{context.Controller ?? "Reservation"}/{context.Action}";
            if (values.Remove("id", out var id) || values.Remove("reservationId", out id)) path += "/" + id;
            var query = string.Join("&", values.Where(v => v.Value != null).Select(v => $"{v.Key}={Uri.EscapeDataString(v.Value!.ToString()!)}"));
            return query.Length == 0 ? path : path + "?" + query;
        }
        public string? Content(string? contentPath) => contentPath;
        public bool IsLocalUrl(string? url) => true;
        public string? Link(string? routeName, object? values) => null;
        public string? RouteUrl(UrlRouteContext routeContext) => null;
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class Translator : ITranslator
    {
        public string this[string key] => key;
        public string Lang => "tr";
        public bool IsRtl => false;
        public string NativeName => "Türkçe";
        public string FlagIcon => "";
        public string Url(string path) => "/tr" + path;
    }
}
