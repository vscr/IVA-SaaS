extern alias WebHost;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using AgencyController = WebHost::IVA.HotelManagement.Web.Controllers.Admin.AgencyController;

namespace IVA.HotelManagement.Tests;

// Acente A-0 (16.11.2026, Acente-Sayfalari-Tasarim §7): küçük hata düzeltmeleri.
//   • "Bekleyen Acente Onayları" yalnız acente talebini listeler; havale bekleyen web rezervasyonu listede yok.
//   • Onay Bugün ekranının sürüm kontrollü yolundan geçer: sayfa açıldıktan sonra değişen talep onaylanmaz.
//   • Acente oda fiyatı kaydı odanın genel kahvaltı fiyatını değiştirmez.
//   • Portal misafir adını satır içi koda yazmaz (data-* + JSON). HTTP turu AgencyA0HttpTests'te.
// Süre aşımı testi: TenantJobTests.ExpiryKeepsAgencyRequestWithinApprovalWindowButCancelsUnpaidWebReservations.
public sealed class AgencyA0Tests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly DateTime Day = DateTime.Today.AddDays(30);

    private static ApplicationDbContext Db(DbContextOptions<ApplicationDbContext>? options = null) =>
        new(options ?? Memory(), new Scope(Tenant));

    private static DbContextOptions<ApplicationDbContext> Memory() => new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options;

    private static async Task<(Room Room, Agency Agency, Reservation AgencyRequest, Reservation WebPending)> SeedAsync(ApplicationDbContext db)
    {
        var room = new Room { Name = "Synthetic room", RoomCode = "101", BasePrice = 1000, Capacity = 4, BaseGuestCount = 2, IsActive = true,
            BreakfastPricePerPersonPerNight = 150 };
        var agency = new Agency { Name = "Synthetic agency", IsActive = true };
        var request = new Reservation { Room = room, Agency = agency, GuestName = "Agency guest", GuestCount = 2, CheckInDate = Day,
            CheckOutDate = Day.AddDays(2), Status = ReservationStatus.Pending, Source = ReservationSources.Agency,
            PaymentMethod = PaymentMethods.Cash, TotalPrice = 2000, Notes = "Acente rezervasyonu: Synthetic agency" };
        var web = new Reservation { Room = room, GuestName = "Web guest", GuestCount = 2, CheckInDate = Day.AddDays(5),
            CheckOutDate = Day.AddDays(6), Status = ReservationStatus.Pending, Source = ReservationSources.Direct,
            PaymentMethod = PaymentMethods.BankTransfer, TotalPrice = 1000 };
        db.AddRange(room, agency, request, web);
        await db.SaveChangesAsync();
        return (room, agency, request, web);
    }

    [Fact]
    public async Task ApprovalsListFilterReturnsOnlyAgencyRequests()
    {
        await using var db = Db();
        var (_, _, request, web) = await SeedAsync(db);
        var repository = new ReservationRepository(db);

        var (agencyOnly, count) = await repository.GetFilteredAsync(new ReservationFilterDto
            { Status = ReservationStatus.Pending, AgencyOnly = true, PageSize = 200 });
        Assert.Equal(1, count);
        Assert.Equal(request.Id, Assert.Single(agencyOnly).Id);

        // Filtre verilmeyince (Rezervasyonlar listesi, Bugün ekranı) web bekleyen kaydı yine görünür.
        var (all, _) = await repository.GetFilteredAsync(new ReservationFilterDto { Status = ReservationStatus.Pending, PageSize = 200 });
        Assert.Equal(new[] { request.Id, web.Id }.Order(), all.Select(r => r.Id).Order());
    }

    [Fact]
    public async Task AgencyApprovalUsesVersionAndRefusesChangedOrNonAgencyReservations()
    {
        var options = Memory();
        await using var db = Db(options);
        var (_, _, request, web) = await SeedAsync(db);
        var notified = new List<string>();
        var approvals = Service(db, notified);

        var versions = await approvals.VersionsAsync(new[] { request.Id, web.Id, 9999 });
        Assert.Equal(new[] { request.Id, web.Id }.Order(), versions.Keys.Order());

        // Acente talebi olmayan kayıt bu yoldan onaylanmaz (sürüm doğru olsa da).
        var (webOk, webError) = await approvals.ApproveAgencyRequestAsync(web.Id, versions[web.Id]);
        Assert.False(webOk);
        Assert.Equal("Bu rezervasyon bir acente talebi değil.", webError);

        // Sayfa açıldıktan sonra acente talebi düzenledi: eski sürümle onay reddedilir, kayıt beklemede kalır.
        await using (var other = Db(options))
        {
            var row = await other.Reservations.SingleAsync(r => r.Id == request.Id);
            row.CheckOutDate = row.CheckOutDate.AddDays(1);
            row.TotalPrice = 3000;
            await other.SaveChangesAsync();
        }
        var (staleOk, staleError) = await approvals.ApproveAgencyRequestAsync(request.Id, versions[request.Id]);
        Assert.False(staleOk);
        Assert.Equal(DashboardApprovalService.AgencyRequestChanged, staleError);
        Assert.False((await approvals.ApproveAgencyRequestAsync(request.Id, "")).Success);

        // Güncel sürümle onaylanır; ikinci deneme (artık beklemede değil) reddedilir.
        db.ChangeTracker.Clear();
        var fresh = (await approvals.VersionsAsync(new[] { request.Id }))[request.Id];
        Assert.Equal((true, (string?)null), await approvals.ApproveAgencyRequestAsync(request.Id, fresh));
        Assert.False((await approvals.ApproveAgencyRequestAsync(request.Id, fresh)).Success);

        await using var check = Db(options);
        var statuses = await check.Reservations.AsNoTracking().ToDictionaryAsync(r => r.Id, r => r.Status);
        Assert.Equal(ReservationStatus.Confirmed, statuses[request.Id]);
        Assert.Equal(ReservationStatus.Pending, statuses[web.Id]);
        Assert.Equal(new[] { $"status:{request.Id}" }, notified);
    }

    [Fact]
    public async Task AgencyRoomPriceSaveLeavesRoomBreakfastPriceUnchanged()
    {
        await using var db = Db();
        var (room, agency, _, _) = await SeedAsync(db);
        var agencyService = new AgencyService(db,
            new BlockedDateService(db, new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), new Scope(Tenant))),
            new SubscriptionServiceTests.Frozen(DateTimeOffset.UtcNow));
        var http = new DefaultHttpContext();
        var controller = new AgencyController(agencyService, db, Service(db, []), null!)
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new NoTempData())
        };

        await controller.SetRoomPrice(agency.Id, room.Id, 800m);

        db.ChangeTracker.Clear();
        Assert.Equal(800m, (await db.AgencyRoomPrices.SingleAsync()).PricePerNight);
        Assert.Equal(150m, (await db.Rooms.SingleAsync()).BreakfastPricePerPersonPerNight);
        // Eski formun "breakfastPrice" alanı artık işlemde yok: bağlanacak parametre kalmadı.
        Assert.DoesNotContain(typeof(AgencyController).GetMethod(nameof(AgencyController.SetRoomPrice))!.GetParameters(),
            p => p.Name!.Contains("breakfast", StringComparison.OrdinalIgnoreCase));
        // Acente ekranında kahvaltı fiyatı alanı yok; oda adı satır içi koda yazılmaz.
        var edit = View("Admin", "Agency", "_AgencyDrawer.cshtml");
        Assert.DoesNotContain("name=\"breakfastPrice\"", edit);
        Assert.DoesNotContain("onclick=\"openPriceModal", edit);
    }

    [Fact]
    public void PortalViewDoesNotConcatenateAgencyDataIntoInlineScript()
    {
        var portal = View("Agency", "Index.cshtml") + View("Agency", "_PortalReservations.cshtml");
        Assert.DoesNotContain("Html.Raw", portal);
        Assert.DoesNotContain("'@res.", portal);
        Assert.DoesNotContain("onclick=\"openCancelModal", portal);
        Assert.DoesNotContain("onclick=\"openEditModal", portal);
        Assert.Contains("class=\"agency-guest-name\">@res.GuestName</h2>", portal);
        Assert.DoesNotContain("data-reservations=", portal);
    }

    private static string View(params string[] parts) =>
        File.ReadAllText(Path.Combine([IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web", "Views", .. parts]));

    private static DashboardApprovalService Service(ApplicationDbContext db, List<string> notified)
    {
        var rooms = new RoomRepository(db);
        var cache = new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), new Scope(Tenant));
        var reservations = new ReservationService(new ReservationRepository(db), rooms, new RoomPricingService(new RoomPricingRepository(db), rooms),
            new BlockedDateService(db, cache), new KeyTranslator(), new ExtraServiceService(db), cache, db);
        return new DashboardApprovalService(db, reservations, new TenantAvailabilityCache(cache),
            DashboardApprovalT3cTests.Notifications.For(notified), NullLogger<DashboardApprovalService>.Instance);
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class KeyTranslator : ITranslator
    {
        public string this[string key] => key;
        public string Lang => "tr";
        public bool IsRtl => false;
        public string NativeName => "tr";
        public string FlagIcon => "";
        public string Url(string path) => path;
    }

    private sealed record Scope(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}
