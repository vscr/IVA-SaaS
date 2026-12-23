extern alias WebHost;

using System.Globalization;
using System.Net;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using ExtraServiceController = WebHost::IVA.HotelManagement.Web.Controllers.Admin.ExtraServiceController;

namespace IVA.HotelManagement.Tests;

// Fiyat sistemi uçtan uca testi (Codex, Prova, 23.11.2026) bulguları:
//   H2 — çok odalı grup onayında oda başına iptal koşulu ve ön ödeme (onay sayfası ve grup e-postası).
//   H3 — panel iptal penceresi rezervasyonda dondurulan koşulu hatırlatır (JS tarafı: js/reservation-cancel.test.js).
//   H4 — rezervasyonda kullanılmış ek hizmet silinmez (HTTP 500 yerine açıklama ve "Pasife al"); kullanılmamış silinir.
//   (H1 — oda penceresi: js/reservation-wizard-room-dialog.test.js ve GuestStayQuoteTests.)
public sealed class PriceE2eFindingsTests
{
    private static readonly DateTime Today = new(2026, 11, 24);

    // ===== H2: KARIŞIK PLANLI GRUP — ODA BAŞINA KOŞUL =====

    private static RoomPolicySummary.Terms Standard(decimal prepayment = 2800) =>
        new(false, new DateTime(2027, 2, 1), prepayment, "TEST - İptal Kış: Girişten 7 gün öncesine kadar (1 Şubat 2027) ücretsiz iptal.\nÖn ödeme: 1 gecelik konaklama bedeli (₺2.800).");
    private static RoomPolicySummary.Terms NonRefundable(decimal prepayment = 5208) =>
        new(true, null, prepayment, "TEST - İade edilmez %7: Bu fiyat iade edilmez.\nÖn ödeme: konaklamanın tamamı (₺5.208).");

    [Fact]
    public void Group_room_terms_short_line_uses_frozen_fields()
    {
        string? None(string _) => null;
        Assert.Equal("1 Şubat 2027 tarihine kadar ücretsiz iptal · ön ödeme ₺2.800", RoomPolicySummary.Short(Standard(), None, "tr", Today));
        Assert.Equal("İade edilmez · ön ödeme ₺5.208", RoomPolicySummary.Short(NonRefundable(), None, "tr", Today));
        // Son gün geçtiyse ücretsiz iptal sözü verilmez; ön ödeme yoksa yalnız koşul.
        Assert.Equal("Ücretsiz iptal yok", RoomPolicySummary.Short(Standard(0), None, "tr", new DateTime(2027, 2, 2)));
        // Çeviri varsa çeviri; İngilizcede tarih İngilizce.
        var en = new Dictionary<string, string> { ["policy.room_free_until"] = "Free cancellation until {0}", ["policy.room_prepayment"] = "prepayment {0}" };
        Assert.Equal("Free cancellation until 1 February 2027 · prepayment ₺2.800",
            RoomPolicySummary.Short(Standard(), k => en.GetValueOrDefault(k), "en", Today));
        // Bozuk çeviri şablonu istisna atmaz, Türkçe yedeğe düşer; "[anahtar]" çevrilmemiş sayılır.
        Assert.Equal("İade edilmez · ön ödeme ₺5.208",
            RoomPolicySummary.Short(NonRefundable(), k => k == "policy.room_prepayment" ? "{3}" : "[" + k + "]", "tr", Today));
    }

    [Fact]
    public void Group_room_terms_differ_only_when_a_frozen_condition_differs()
    {
        Assert.True(RoomPolicySummary.Differ([Standard(), NonRefundable()]));
        Assert.False(RoomPolicySummary.Differ([Standard(), Standard()]));
        Assert.False(RoomPolicySummary.Differ([NonRefundable()]));
        Assert.True(RoomPolicySummary.Differ([Standard(), Standard() with { FreeCancellationUntil = new DateTime(2027, 2, 7) }]));
        Assert.False(RoomPolicySummary.Recorded(new RoomPolicySummary.Terms(false, null, 0, null)));
    }

    [Fact]
    public void Group_guest_email_lists_each_rooms_terms_when_they_differ()
    {
        var settings = new Dictionary<string, string?> { [StayPolicy.CheckInTimeKey] = "15:00", [StayPolicy.CheckOutTimeKey] = "11:00" };
        var until = DateTime.Today.AddDays(30);
        Reservation Room(bool nonRefundable, decimal prepayment) => new()
        {
            NonRefundable = nonRefundable, FreeCancellationUntil = nonRefundable ? null : until, PrepaymentAmount = prepayment,
            CancellationPolicyText = nonRefundable ? "NR: iade edilmez" : "Standart: ücretsiz iptal"
        };
        var mixed = new List<Reservation> { Room(false, 2800), Room(true, 5208) };
        var lines = ReservationNotificationService.GroupTermsLines(mixed, new(), "tr", DateTime.Today);
        Assert.Equal($"{until.ToString("d MMMM yyyy", CultureInfo.GetCultureInfo("tr-TR"))} tarihine kadar ücretsiz iptal · ön ödeme ₺2.800", lines[0]);
        Assert.Equal("İade edilmez · ön ödeme ₺5.208", lines[1]);
        // Koşullar farklıyken bilgi satırı ilk odanın ücretsiz iptal tarihini bütün gruba vaat etmez.
        Assert.Equal("Giriş saati 15:00, çıkış saati 11:00.", ReservationNotificationService.GroupStayInfoLine(new(), settings, mixed));

        // Aynı koşullu grupta eski görünüm: oda satırı yok, bilgi satırında ücretsiz iptal tarihi var.
        var same = new List<Reservation> { Room(false, 2800), Room(false, 2800) };
        Assert.All(ReservationNotificationService.GroupTermsLines(same, new(), "tr", DateTime.Today), Assert.Null);
        Assert.Contains("Ücretsiz iptal:", ReservationNotificationService.GroupStayInfoLine(new(), settings, same));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Mixed_plan_group_confirmation_shows_each_rooms_terms_and_total_prepayment()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "price-h2");
        var checkIn = DateTime.Today.AddDays(60);
        var freeUntil = checkIn.AddDays(-7);
        var token = GuestAccessTokens.Create();
        int first;
        await using (var scope = await ScopeAsync(host, hotel.Id))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var second = new Room { RoomCode = "202", Name = "Standart Oda 202", IsActive = true, Capacity = 2, BaseGuestCount = 2, BasePrice = 2800 };
            db.Rooms.Add(second);
            await db.SaveChangesAsync();
            Reservation Row(int room, bool nonRefundable, decimal total, decimal prepayment, int nights, string text) => new()
            {
                RoomId = room, GuestName = "Synthetic Group", GuestEmail = "group@example.test", GuestCount = 2,
                CheckInDate = checkIn, CheckOutDate = checkIn.AddDays(2), Status = ReservationStatus.Pending,
                Source = ReservationSources.Direct, PaymentMethod = PaymentMethods.BankTransfer, TotalPrice = total,
                ExternalId = "GRP-PRICE-H2", GuestAccessToken = token, NonRefundable = nonRefundable,
                FreeCancellationUntil = nonRefundable ? null : freeUntil, PrepaymentAmount = prepayment, PrepaymentNights = nights,
                CancellationPolicyName = nonRefundable ? "İade edilmez" : "Genel koşullar", CancellationPolicyText = text,
                RatePlanName = nonRefundable ? "İade edilmez" : null
            };
            var a = Row(hotel.Room, false, 5600, 2800, 1, "Genel koşullar: Girişten 7 gün öncesine kadar ücretsiz iptal.\nÖn ödeme: 1 gecelik konaklama bedeli (₺2.800).");
            var b = Row(second.Id, true, 5208, 5208, 2, "İade edilmez: Bu fiyat iade edilmez.\nÖn ödeme: konaklamanın tamamı (₺5.208).");
            db.Reservations.AddRange(a, b);
            await db.SaveChangesAsync();
            first = a.Id;
        }

        using var guest = host.Client(hotel.Host);
        var html = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(guest, $"/Reservation/Confirmation/{first}?t={token}"));
        var date = freeUntil.ToString("d MMMM yyyy", CultureInfo.GetCultureInfo("tr-TR"));
        Assert.Matches($"data-room-policy=\"{first}\">\\s*<strong>Bungalov 1 · B1</strong>:\\s*{date} tarihine kadar ücretsiz iptal · ön ödeme ₺2\\.800", html);
        Assert.Matches("<strong>Standart Oda 202 · 202</strong>:\\s*İade edilmez · ön ödeme ₺5\\.208", html);
        // İki odanın tam metni de görünür (yalnız ilk odanınki değil); toplam ön ödeme iki odanın toplamı.
        Assert.Contains("Bu fiyat iade edilmez.", html);
        Assert.Contains("Girişten 7 gün öncesine kadar ücretsiz iptal.", html);
        Assert.Contains("Toplam ön ödeme (tüm odalar): ₺8.008", html);
        Assert.Contains("₺10.808", html);
    }

    // ===== H3: PANEL İPTAL PENCERESİ KAYITLI KOŞULU HATIRLATIR =====

    [Theory]
    // R2: iade edilmez, ön ödeme konaklamanın tamamı.
    [InlineData(true, null, 6203, "2026-11-24", "Bu rezervasyon iade edilmez: ücretsiz iptal yok, ön ödeme ₺6.203,00.")]
    [InlineData(true, "2027-02-07", 0, "2026-11-24", "Bu rezervasyon iade edilmez: ücretsiz iptal yok.")]
    // R1: son gün 7 Şubat; son gün dahil ücretsiz, ertesi gün süre geçti.
    [InlineData(false, "2027-02-07", 2800, "2026-11-24", "Ücretsiz iptal 7 Şubat 2027 tarihine kadar; bugün iptal ücretsiz. Ön ödeme ₺2.800,00.")]
    [InlineData(false, "2027-02-07", 2800, "2027-02-07", "Ücretsiz iptal 7 Şubat 2027 tarihine kadar; bugün iptal ücretsiz. Ön ödeme ₺2.800,00.")]
    [InlineData(false, "2027-02-07", 0, "2027-02-08", "Ücretsiz iptal süresi geçti (son gün 7 Şubat 2027).")]
    // Panelden/kanaldan girilen kayıt: koşul yok, pencere eskisi gibi.
    [InlineData(false, null, 0, "2026-11-24", null)]
    public void Cancel_dialog_reminds_the_frozen_terms(bool nonRefundable, string? freeUntil, int prepayment, string today, string? expected)
    {
        DateTime? until = freeUntil == null ? null : DateTime.Parse(freeUntil, CultureInfo.InvariantCulture);
        var hotelNow = DateTime.Parse(today, CultureInfo.InvariantCulture).AddHours(23).AddMinutes(30);
        Assert.Equal(expected, CancellationTermsReminder.Panel(nonRefundable, until, prepayment, hotelNow));
    }

    // ===== H4: KULLANILMIŞ EK HİZMET SİLİNMEZ (500 YOK), KULLANILMAMIŞ SİLİNİR =====

    [Fact]
    public async Task Extra_service_used_in_a_reservation_is_kept_and_unused_one_is_deleted()
    {
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, SingleTenantCompatibility.CreateContext());
        var room = new Room { Name = "Bungalov", RoomCode = "B1", Capacity = 2, BaseGuestCount = 2, BasePrice = 1000, IsActive = true };
        var used = new ExtraService { Name = "Kahvaltı paketi", PricingType = ExtraServicePricingType.PerPersonPerNight, IsActive = true };
        var unused = new ExtraService { Name = "Transfer", PricingType = ExtraServicePricingType.FixedPerReservation, IsActive = true };
        db.AddRange(room, used, unused);
        await db.SaveChangesAsync();
        db.RoomExtraServices.AddRange(new RoomExtraService { RoomId = room.Id, ExtraServiceId = used.Id, Price = 300 },
            new RoomExtraService { RoomId = room.Id, ExtraServiceId = unused.Id, Price = 500 });
        Reservation Booking(ReservationStatus status) => new()
        {
            RoomId = room.Id, GuestName = "Synthetic", GuestCount = 2, CheckInDate = Today.AddDays(70), CheckOutDate = Today.AddDays(72),
            Status = status, Source = ReservationSources.Direct, PaymentMethod = PaymentMethods.BankTransfer, TotalPrice = 3200,
            ExtraServices = { new ReservationExtraService { ExtraServiceId = used.Id, Price = 300, TotalAmount = 1200, ExtraServiceName = "Kahvaltı paketi" } }
        };
        db.Reservations.AddRange(Booking(ReservationStatus.Cancelled), Booking(ReservationStatus.Pending));
        await db.SaveChangesAsync();
        var service = new ExtraServiceService(db);

        // Kullanılmış: silinmez, rezervasyon satırları ve hizmet durur; sayı iptal edilen dahil 2 rezervasyon.
        var refused = await service.DeleteAsync(used.Id);
        Assert.Equal(ExtraServiceDeleteResult.InUse(2), refused);
        Assert.True(await db.ExtraServices.AnyAsync(x => x.Id == used.Id));
        Assert.Equal(2, await db.ReservationExtraServices.CountAsync(x => x.ExtraServiceId == used.Id));
        Assert.Equal(2, await db.Reservations.CountAsync());
        Assert.Equal("Bu hizmet 2 rezervasyonda kullanıldığı için silinemez; misafire gösterilmemesi için pasife alın.",
            ExtraServiceController.InUseMessage(refused.ReservationCount));

        // Önerilen yol: pasife al (misafire gösterilmez), geçmiş aynı.
        Assert.True(await service.DeactivateAsync(used.Id));
        Assert.False((await db.ExtraServices.SingleAsync(x => x.Id == used.Id)).IsActive);
        Assert.DoesNotContain(await service.GetActiveByRoomIdAsync(room.Id), x => x.ExtraServiceId == used.Id);
        Assert.False(await service.DeactivateAsync(999_999));

        // Kullanılmamış: bugünkü gibi silinir.
        Assert.Equal(ExtraServiceDeleteResult.Removed, await service.DeleteAsync(unused.Id));
        Assert.False(await db.ExtraServices.AnyAsync(x => x.Id == unused.Id));
        Assert.Equal(ExtraServiceDeleteResult.Missing, await service.DeleteAsync(unused.Id));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Deleting_a_used_extra_service_over_http_never_returns_500_and_offers_deactivation()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var hotel = await SeedAsync(host, "price-h4");
        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(hotel.Id, "Synthetic extras", [ModuleKeys.ExtraServices]);
        int used, unused, reservation;
        await using (var scope = await ScopeAsync(host, hotel.Id))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var a = new ExtraService { Name = "Synthetic breakfast", PricingType = ExtraServicePricingType.PerPersonPerNight, IsActive = true };
            var b = new ExtraService { Name = "Synthetic transfer", PricingType = ExtraServicePricingType.FixedPerReservation, IsActive = true };
            db.ExtraServices.AddRange(a, b);
            await db.SaveChangesAsync();
            db.RoomExtraServices.AddRange(new RoomExtraService { RoomId = hotel.Room, ExtraServiceId = a.Id, Price = 300 },
                new RoomExtraService { RoomId = hotel.Room, ExtraServiceId = b.Id, Price = 500 });
            var booking = new Reservation
            {
                RoomId = hotel.Room, GuestName = "Synthetic", GuestCount = 2, CheckInDate = DateTime.Today.AddDays(70),
                CheckOutDate = DateTime.Today.AddDays(72), Status = ReservationStatus.Cancelled, Source = ReservationSources.Direct,
                PaymentMethod = PaymentMethods.BankTransfer, TotalPrice = 3200,
                ExtraServices = { new ReservationExtraService { ExtraServiceId = a.Id, Price = 300, TotalAmount = 1200, ExtraServiceName = "Synthetic breakfast" } }
            };
            db.Reservations.Add(booking);
            await db.SaveChangesAsync();
            (used, unused, reservation) = (a.Id, b.Id, booking.Id);
        }

        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        const string index = "/Admin/ExtraService";
        using (var refused = await IsolatedSaasHost.PostAsync(owner, index, $"{index}/Delete/{used}", new()))
        {
            Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
            Assert.EndsWith("#es-" + used, refused.Headers.Location!.OriginalString);
        }
        var page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, index));
        const string message = "Bu hizmet 1 rezervasyonda kullanıldığı için silinemez; misafire gösterilmemesi için pasife alın.";
        Assert.Contains($"<p data-toast-type=\"warning\">{message}</p>", page);
        Assert.Matches($"data-extra-in-use=\"{used}\"[\\s\\S]*?{Escape(message)}[\\s\\S]*?/Admin/ExtraService/Deactivate/{used}", page);

        await using (var scope = await ScopeAsync(host, hotel.Id))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.True(await db.ExtraServices.AnyAsync(x => x.Id == used && x.IsActive));
            Assert.Equal(1, await db.ReservationExtraServices.CountAsync(x => x.ReservationId == reservation && x.ExtraServiceId == used));
            Assert.True(await db.Reservations.AnyAsync(x => x.Id == reservation));
        }

        // "Pasife al" aynı yerden: hizmet pasif, rezervasyon satırı duruyor; mesaj bir kez gösterildi.
        using (var deactivated = await IsolatedSaasHost.PostAsync(owner, index, $"{index}/Deactivate/{used}", new()))
            Assert.Equal(HttpStatusCode.Redirect, deactivated.StatusCode);
        page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, index));
        Assert.DoesNotContain("data-extra-in-use", page);
        Assert.Contains("\"Synthetic breakfast\" ek hizmeti pasife alındı.", page);

        // Kullanılmamış hizmet silinir; oda ataması da gider.
        using (var removed = await IsolatedSaasHost.PostAsync(owner, index, $"{index}/Delete/{unused}", new()))
            Assert.Equal(HttpStatusCode.Redirect, removed.StatusCode);
        await using (var scope = await ScopeAsync(host, hotel.Id))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.False((await db.ExtraServices.SingleAsync(x => x.Id == used)).IsActive);
            Assert.False(await db.ExtraServices.AnyAsync(x => x.Id == unused));
            Assert.False(await db.RoomExtraServices.AnyAsync(x => x.ExtraServiceId == unused));
            Assert.Equal(1, await db.ReservationExtraServices.CountAsync(x => x.ExtraServiceId == used));
        }
    }

    private static string Escape(string text) => System.Text.RegularExpressions.Regex.Escape(text);

    // ===== YARDIMCILAR =====

    private sealed record Hotel(Guid Id, string Host, int Room, string Email);

    private static async Task<Hotel> SeedAsync(IsolatedSaasHost host, string slug)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var result = await sp.GetRequiredService<TenantOnboardingService>().CreateAsync(slug, "Synthetic " + slug,
            slug + "@example.test", IsolatedSaasHost.Password, "Synthetic Owner");
        var catalog = sp.GetRequiredService<TenantCatalogService>();
        var domain = await catalog.AddDomainAsync(result.Tenant.Id, slug + ".localhost");
        await catalog.VerifyDomainAsync(result.Tenant.Id, domain.Id);
        await catalog.SetActiveAsync(result.Tenant.Id, true);
        await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(result.Tenant.Id);
        var settings = sp.GetRequiredService<ISiteSettingService>();
        await settings.SetValueAsync("setup_completed", "true");
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var room = new Room { RoomCode = "B1", Name = "Bungalov 1", IsActive = true, Capacity = 4, BaseGuestCount = 2, BasePrice = 1000 };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        return new Hotel(result.Tenant.Id, domain.Host, room.Id, slug + "@example.test");
    }

    private static async Task<AsyncServiceScope> ScopeAsync(IsolatedSaasHost host, Guid tenant)
    {
        var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(tenant);
        return scope;
    }
}
