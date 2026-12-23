using System.Security.Claims;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Controllers.Admin;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;
using Stub = IVA.HotelManagement.Tests.NotificationDeliveryTests.Stub;

namespace IVA.HotelManagement.Tests;

// Heritage T3b — rezervasyon listesi. Korunan kurallar:
//   • Liste adresleri tek yardımcıdan: bir filtreyi açıp kapatmak diğerlerini ve sıralamayı korur, sayfa sıfırlanır,
//     değerler kodlanır; grup bağlantısı diğer filtreleri kaldırıp grup kimliğiyle arar.
//   • Yeni hızlı filtreler (Bugün Çıkış, Konaklayanlar, İptalleri Dahil Etme) ve "Ödemesi Eksik" toplamları sunucuda;
//     grup boyutu ve ek hizmetler tenant sınırını aşmaz.
//   • Sayfa/sayfa boyutu adresten sınırlanır, aralık dışı sayfa son sayfaya düşer; sıralama/sayfalama AJAX'ta yalnız
//     liste parçası döner. Dönüş adresi yalnız yerel adres olabilir.
//   • "Kalıcı Sil" yalnız iptal edilmiş, Booking/Airbnb dışı kaydı siler.
public sealed class ReservationListT3bTests
{
    // ===== ReservationListQuery =====

    [Fact]
    public void Toggle_keeps_other_filters_and_sort_resets_page_and_encodes_values()
    {
        var q = new ReservationListQuery(new ReservationFilterDto
        {
            SearchTerm = " a&b ", Status = ReservationStatus.Pending, Page = 3, SortBy = "GuestName", SortDir = "asc"
        });

        Assert.Equal("/Admin/ReservationManagement?SearchTerm=a%26b&Status=0&CheckoutToday=true&SortBy=GuestName&SortDir=asc",
            q.Toggle("CheckoutToday", "true", isOn: false));
        // Açık çipe tıklamak yalnız onu kapatır.
        Assert.Equal("/Admin/ReservationManagement?SearchTerm=a%26b&SortBy=GuestName&SortDir=asc",
            q.Toggle("Status", "0", isOn: true));
        Assert.Equal("/Admin/ReservationManagement?Page=2&SearchTerm=a%26b&Status=0&SortBy=GuestName&SortDir=asc", q.PageUrl(2));
        Assert.Equal("/Admin/ReservationManagement?SearchTerm=a%26b&Status=0&SortBy=GuestName&SortDir=desc", q.SortUrl("GuestName"));
        Assert.Equal("/Admin/ReservationManagement?SearchTerm=a%26b&Status=0&SortBy=TotalPrice&SortDir=asc", q.SortUrl("TotalPrice"));
        Assert.Equal("/Admin/ReservationManagement/Export?SearchTerm=a%26b&Status=0&SortBy=GuestName&SortDir=asc", q.ExportUrl);
    }

    [Fact]
    public void Active_filters_have_readable_labels_and_remove_only_themselves()
    {
        var filter = new ReservationFilterDto
        {
            Source = ReservationSources.Booking, RoomId = 7, PaymentStatus = PaymentFilterOption.Partial,
            DateFrom = new DateTime(2026, 10, 1), CurrentlyStaying = true, ExcludeCancelled = true
        };
        var q = new ReservationListQuery(filter,
            rooms: [new SelectListItem("Oda 101", "7")],
            sources: [new SelectListItem("Booking.com", ReservationSources.Booking)],
            paymentStatuses: [new SelectListItem("Kısmi Ödenmiş", "3")]);

        var active = q.ActiveFilters().ToDictionary(f => f.Label, f => f.RemoveUrl);
        Assert.Equal(new[] { "Ödeme: Kısmi Ödenmiş", "Oda 101", "Kaynak: Booking.com", "Giriş: 01.10.2026 ve sonrası", "Konaklayanlar", "İptaller hariç" },
            active.Keys);
        Assert.Equal("/Admin/ReservationManagement?RoomId=7&PaymentStatus=3&DateFrom=2026-10-01&ExcludeCancelled=true&CurrentlyStaying=true&SortBy=CreatedAt&SortDir=desc",
            active["Kaynak: Booking.com"]);
        Assert.True(q.HasAnyFilter);
        // Oda, kaynak, kısmi ödeme ve tarih ayrıntılı bölümde; çipli filtreler sayılmaz.
        Assert.Equal(4, q.AdvancedCount);
        // Grup bağlantısı diğer filtreleri kaldırır, grup kimliğiyle arar, girişe göre sıralar.
        Assert.Equal("/Admin/ReservationManagement?SearchTerm=GRP-AB12&SortBy=CheckInDate&SortDir=asc", q.GroupUrl("GRP-AB12"));
    }

    [Fact]
    public void Quick_chip_filters_do_not_open_the_advanced_section()
    {
        var today = DateTime.Today;
        var q = new ReservationListQuery(new ReservationFilterDto
        {
            Status = ReservationStatus.Pending, PaymentStatus = PaymentFilterOption.Incomplete, DateFrom = today, DateTo = today,
            OverdueCheckout = true, CheckoutToday = true
        });

        Assert.True(q.IsTodayCheckIn);
        Assert.Equal(0, q.AdvancedCount);
        Assert.Contains(q.ActiveFilters(), f => f.Label == "Bugün giriş" && !f.RemoveUrl.Contains("DateFrom") && !f.RemoveUrl.Contains("DateTo"));
        Assert.False(new ReservationListQuery(null).HasAnyFilter);
    }

    // ===== Controller =====

    [Fact]
    public async Task Index_clamps_paging_falls_back_to_the_last_page_and_returns_only_the_list_for_ajax()
    {
        var calls = 0;
        var reservations = Stub.For<IReservationService>(m => m.Name switch
        {
            nameof(IReservationService.GetFilteredReservationsAsync) => Task.FromResult(++calls == 1
                ? new PagedResult<ReservationListDto> { TotalCount = 25, Page = 9, PageSize = 20 }
                : new PagedResult<ReservationListDto> { Items = [new ReservationListDto { Id = 1 }], TotalCount = 25, Page = 2, PageSize = 20 }),
            _ => throw new InvalidOperationException(m.Name)
        });
        var controller = Management(reservations, Principal("Admin"), ajax: true);
        var filter = new ReservationFilterDto { Page = 9, PageSize = 500 };

        var result = await controller.Index(filter);

        Assert.Equal("~/Views/Admin/Reservations/_ReservationListPartial.cshtml", Assert.IsType<PartialViewResult>(result).ViewName);
        Assert.Equal((2, 20, 2), (filter.Page, filter.PageSize, calls));
        Assert.True((bool)controller.ViewBag.CanEdit);
        Assert.True((bool)controller.ViewBag.CanChangeStatus);

        filter = new ReservationFilterDto { Page = 0, PageSize = 0 };
        calls = 1;
        await controller.Index(filter);
        Assert.Equal((1, 20), (filter.Page, filter.PageSize));
    }

    [Fact]
    public async Task Index_shows_payment_totals_only_for_the_incomplete_filter_and_staff_only_changes_status()
    {
        var totals = 0;
        var reservations = Stub.For<IReservationService>(m => m.Name switch
        {
            nameof(IReservationService.GetFilteredReservationsAsync) => Task.FromResult(new PagedResult<ReservationListDto> { Page = 1, PageSize = 20 }),
            nameof(IReservationService.GetFilteredPaymentTotalsAsync) => Total(ref totals),
            _ => throw new InvalidOperationException(m.Name)
        });

        var admin = Management(reservations, Principal("Admin"), ajax: false);
        Assert.IsType<ViewResult>(await admin.Index(new ReservationFilterDto { PaymentStatus = PaymentFilterOption.Incomplete }));
        Assert.Equal((5000m, 1250m, 1), ((decimal)admin.ViewBag.FilteredTotalPrice, (decimal)admin.ViewBag.FilteredRemainingPayment, totals));

        var staff = Management(reservations, Principal("Staff"), ajax: false);
        await staff.Index(new ReservationFilterDto { PaymentStatus = PaymentFilterOption.Unpaid });
        Assert.Equal(1, totals);
        Assert.Null(staff.ViewBag.FilteredTotalPrice);
        Assert.False((bool)staff.ViewBag.CanEdit);
        Assert.False((bool)staff.ViewBag.CanCreate);
        Assert.True((bool)staff.ViewBag.CanChangeStatus);

        static Task<(decimal, decimal)> Total(ref int count) { count++; return Task.FromResult((5000m, 1250m)); }
    }

    [Theory]
    [InlineData("/Admin/ReservationManagement?Status=0&Page=2", "/Admin/ReservationManagement?Status=0&Page=2")]
    [InlineData("https://evil.example/phish", "/Admin/ReservationManagement")]
    [InlineData("//evil.example/phish", "/Admin/ReservationManagement")]
    [InlineData(null, "/Admin/ReservationManagement")]
    public async Task Edit_accepts_only_a_local_return_url(string? returnUrl, string expected)
    {
        var controller = Management(Stub.For<IReservationService>(m => throw new InvalidOperationException(m.Name)), Principal("Admin"), ajax: false);

        // Kimlik uyuşmazlığı kayıttan önce reddedilir; dönüş adresi o ana kadar doğrulanmış olmalı.
        Assert.IsType<BadRequestResult>(await controller.Edit(1, new ReservationEditDto { Id = 2 }, false, returnUrl));
        Assert.Equal(expected, (string)controller.ViewBag.ReturnUrl);
    }

    [Theory]
    [InlineData("/Admin/ReservationManagement?Status=0&Page=2", "/Admin/ReservationManagement?Status=0&Page=2")]
    [InlineData("https://evil.example/phish", "/Admin/ReservationManagement")]
    [InlineData("//evil.example/phish", "/Admin/ReservationManagement")]
    [InlineData("/\\evil.example/phish", "/Admin/ReservationManagement")]
    [InlineData(null, "/Admin/ReservationManagement")]
    public async Task Create_accepts_only_a_local_return_url(string? returnUrl, string expected)
    {
        // Dönüş adresi her şeyden önce doğrulanır (form yeniden çizilirse gizli alana da bu yazılır); ayar servisi
        // bu yardımcıda bilerek yok, işlem orada durur.
        var get = Management(Stub.For<IReservationService>(m => throw new InvalidOperationException(m.Name)), Principal("Admin"), ajax: false);
        await Assert.ThrowsAnyAsync<Exception>(() => get.Create(null, null, null, returnUrl));
        Assert.Equal(expected, (string)get.ViewBag.ReturnUrl);

        var post = Management(Stub.For<IReservationService>(m => throw new InvalidOperationException(m.Name)), Principal("Admin"), ajax: false);
        await Assert.ThrowsAnyAsync<Exception>(() => post.Create(new ReservationEditDto(), false, returnUrl));
        Assert.Equal(expected, (string)post.ViewBag.ReturnUrl);
    }

    [Fact]
    public void Saved_reservation_returns_to_its_row_only_on_the_list()
    {
        Assert.Equal("/Admin/ReservationManagement?Status=0&Page=2&SortBy=CheckInDate&SortDir=asc#res-7",
            ReservationManagementController.WithRowFragment("/Admin/ReservationManagement?Status=0&Page=2&SortBy=CheckInDate&SortDir=asc", 7));
        Assert.Equal("/Admin/ReservationManagement#res-7", ReservationManagementController.WithRowFragment(ReservationListQuery.ListPath, 7));
        Assert.Equal("/Admin/ReservationManagement#top", ReservationManagementController.WithRowFragment("/Admin/ReservationManagement#top", 7));
        Assert.Equal("/Admin/ReservationManagement/Detail/7", ReservationManagementController.WithRowFragment("/Admin/ReservationManagement/Detail/7", 7));
    }

    [Theory]
    [InlineData(ReservationStatus.Confirmed, ReservationSources.Direct, false, "Yalnız iptal edilmiş rezervasyon kalıcı olarak silinebilir.")]
    [InlineData(ReservationStatus.Cancelled, ReservationSources.Booking, false, "Bu rezervasyon dış platformdan (Booking/Airbnb) geldiği için silinemez.")]
    [InlineData(ReservationStatus.Cancelled, ReservationSources.Airbnb, false, "Bu rezervasyon dış platformdan (Booking/Airbnb) geldiği için silinemez.")]
    [InlineData(ReservationStatus.Cancelled, ReservationSources.Direct, true, null)]
    public async Task Delete_removes_only_cancelled_non_ota_reservations(ReservationStatus status, string source, bool deleted, string? error)
    {
        var deletes = 0;
        var reservations = Stub.For<IReservationService>(m => m.Name switch
        {
            nameof(IReservationService.GetForEditAsync) => Task.FromResult<ReservationEditDto?>(new ReservationEditDto { Id = 5, Status = status, Source = source }),
            nameof(IReservationService.DeleteAsync) => Deleted(ref deletes),
            _ => throw new InvalidOperationException(m.Name)
        });
        var controller = Management(reservations, Principal("Admin"), ajax: false);
        controller.Request.Headers.Referer = "https://otel.example/Admin/ReservationManagement?Status=4";

        var redirect = Assert.IsType<RedirectResult>(await controller.Delete(5));

        Assert.Equal("https://otel.example/Admin/ReservationManagement?Status=4", redirect.Url);
        Assert.Equal(deleted ? 1 : 0, deletes);
        Assert.Equal(error, controller.TempData["ErrorMessage"] as string);
        if (deleted) Assert.Equal("#5 rezervasyonu kalıcı olarak silindi.", controller.TempData["SuccessMessage"]);

        static Task<(bool, string?)> Deleted(ref int count) { count++; return Task.FromResult<(bool, string?)>((true, null)); }
    }

    // ===== PostgreSQL: filtreler, toplamlar, grup ve ek hizmet; iki otel =====

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Filters_totals_groups_and_extras_stay_within_the_tenant()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var today = DateTime.Today;
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            platform.Tenants.AddRange(new Tenant { Id = a, Slug = "list-a", Name = "A", IsActive = true },
                new Tenant { Id = b, Slug = "list-b", Name = "B", IsActive = true });
            await platform.SaveChangesAsync();

            int leaving, leavingCancelled, inHouse, inHouseCancelled, arrivingToday, future, groupFirst;
            await using (var hotelA = new ApplicationDbContext(options, new TestTenant(a)))
            {
                var room = await RoomAsync(hotelA);
                var leavingRes = Booking(room, today.AddDays(-2), today, ReservationStatus.CheckedIn, total: 3000, paid: 1000, name: "Ayrılan");
                var leavingCancelledRes = Booking(room, today.AddDays(-2), today, ReservationStatus.Cancelled, name: "İptal Ayrılan");
                var inHouseRes = Booking(room, today.AddDays(-1), today.AddDays(2), ReservationStatus.CheckedIn, total: 2000, paid: 2000, name: "Konaklayan");
                var inHouseCancelledRes = Booking(room, today.AddDays(-1), today.AddDays(2), ReservationStatus.Cancelled, name: "İptal Konaklayan");
                var arrivingRes = Booking(room, today, today.AddDays(1), ReservationStatus.Confirmed, total: 1500, paid: 0, name: "Bugün Gelen");
                var futureRes = Booking(room, today.AddDays(10), today.AddDays(12), ReservationStatus.Confirmed, total: 1000, paid: 1000, name: "İleride");
                var group1 = Booking(room, today.AddDays(20), today.AddDays(22), ReservationStatus.Confirmed, name: "Grup", externalId: "GRP-SHARED");
                var group2 = Booking(room, today.AddDays(20), today.AddDays(22), ReservationStatus.Confirmed, name: "Grup", externalId: "GRP-SHARED");
                var group3 = Booking(room, today.AddDays(20), today.AddDays(22), ReservationStatus.Cancelled, name: "Grup", externalId: "GRP-SHARED");
                hotelA.Reservations.AddRange(leavingRes, leavingCancelledRes, inHouseRes, inHouseCancelledRes, arrivingRes, futureRes, group1, group2, group3);
                await hotelA.SaveChangesAsync();

                var breakfast = new ExtraService { Name = "Kahvaltı", PricingType = ExtraServicePricingType.PerPersonPerNight };
                var transfer = new ExtraService { Name = "Transfer", PricingType = ExtraServicePricingType.FixedPerReservation };
                hotelA.ExtraServices.AddRange(breakfast, transfer);
                await hotelA.SaveChangesAsync();
                hotelA.ReservationExtraServices.AddRange(
                    new ReservationExtraService { ReservationId = leavingRes.Id, ExtraServiceId = breakfast.Id, ExtraServiceName = "Kahvaltı (o gün)",
                        PricingType = ExtraServicePricingType.PerPersonPerNight, Price = 150, TotalAmount = 600 },
                    new ReservationExtraService { ReservationId = leavingRes.Id, ExtraServiceId = transfer.Id, ExtraServiceName = "Transfer",
                        PricingType = ExtraServicePricingType.FixedPerReservation, Price = 400, TotalAmount = 400 });
                await hotelA.SaveChangesAsync();

                (leaving, leavingCancelled, inHouse, inHouseCancelled, arrivingToday, future, groupFirst) =
                    (leavingRes.Id, leavingCancelledRes.Id, inHouseRes.Id, inHouseCancelledRes.Id, arrivingRes.Id, futureRes.Id, group1.Id);
            }
            await using (var hotelB = new ApplicationDbContext(options, new TestTenant(b)))
            {
                // Aynı grup anahtarı ve bugün çıkış B otelinde de var: A'nın listesine, grup boyutuna ya da toplamına girmez.
                var room = await RoomAsync(hotelB);
                hotelB.Reservations.AddRange(
                    Booking(room, today.AddDays(20), today.AddDays(22), ReservationStatus.Confirmed, name: "B Grup", externalId: "GRP-SHARED"),
                    Booking(room, today.AddDays(-1), today, ReservationStatus.CheckedIn, total: 9000, paid: 0, name: "B Ayrılan"));
                await hotelB.SaveChangesAsync();
            }

            await using var readA = new ApplicationDbContext(options, new TestTenant(a));
            var service = Service(readA, a);
            async Task<List<int>> Ids(ReservationFilterDto filter) =>
                (await service.GetFilteredReservationsAsync(filter)).Items.Select(r => r.Id).Order().ToList();

            Assert.Equal(new[] { leaving }, await Ids(new ReservationFilterDto { CheckoutToday = true }));
            Assert.Equal(new[] { inHouse, arrivingToday }.Order(), await Ids(new ReservationFilterDto { CurrentlyStaying = true }));
            // Excel aynı filtre kapsamını taşır (başlık + iki konaklayan; iptal edilen ve B oteli girmez).
            var excel = await new ReservationExcelExportService(new ReservationRepository(readA))
                .ExportToExcelAsync(new ReservationFilterDto { CurrentlyStaying = true, ExcludeCancelled = true });
            using (var workbook = new ClosedXML.Excel.XLWorkbook(new MemoryStream(excel)))
                Assert.Equal(new[] { "Konaklayan", "Bugün Gelen" }.Order(),
                    workbook.Worksheet(1).RowsUsed().Skip(1).Select(r => r.Cell(2).GetString()).Order());
            var withoutCancelled = await Ids(new ReservationFilterDto { ExcludeCancelled = true, PageSize = 100 });
            Assert.Equal(6, withoutCancelled.Count);
            Assert.DoesNotContain(leavingCancelled, withoutCancelled);
            Assert.DoesNotContain(inHouseCancelled, withoutCancelled);

            // Grup kimliğiyle arama yalnız bu otelin grubunu getirir; grup boyutu iptal dahil, B'nin kaydı hariç.
            var group = await service.GetFilteredReservationsAsync(new ReservationFilterDto { SearchTerm = "grp-shared" });
            Assert.Equal(3, group.TotalCount);
            Assert.All(group.Items, r => Assert.Equal(("GRP-SHARED", 3), (r.GroupId, r.GroupSize)));
            Assert.Contains(group.Items, r => r.Id == groupFirst);

            // Ek hizmetler rezervasyon anındaki ad/fiyatla; olmayan kayıtta boş.
            var all = (await service.GetFilteredReservationsAsync(new ReservationFilterDto { PageSize = 100 })).Items;
            Assert.Equal(9, all.Count);
            var leavingDto = all.Single(r => r.Id == leaving);
            Assert.Equal(new[] { ("Kahvaltı (o gün)", 600m, "Yetişkin başı / gece ₺150"), ("Transfer", 400m, "Sabit (tek seferlik)") },
                leavingDto.ExtraServices.Select(x => (x.Name, x.TotalAmount, x.PricingText)));
            Assert.Equal(1000m, leavingDto.ExtraServicesTotal);
            Assert.Equal(("Direct", "Cash", (string?)null, 0), (leavingDto.SourceRaw, leavingDto.PaymentMethodRaw, leavingDto.GroupId, leavingDto.GroupSize));
            Assert.Empty(all.Single(r => r.Id == future).ExtraServices);

            // "Ödemesi Eksik" toplamları bütün sayfalar üzerinden ve yalnız bu otel için (B'nin 9000'i girmez).
            var incomplete = new ReservationFilterDto { PaymentStatus = PaymentFilterOption.Incomplete, PageSize = 1 };
            // Eksik: ayrılan 3000/1000, iki iptal 2000/0, bugün gelen 1500/0, üç grup 2000/0 (tam ödenen iki kayıt girmez).
            Assert.Equal((14500m, 13500m), await service.GetFilteredPaymentTotalsAsync(incomplete));
            Assert.Equal(7, (await service.GetFilteredReservationsAsync(incomplete)).TotalCount);
        }
        finally
        {
            await platform.Database.EnsureDeletedAsync();
        }
    }

    // H-2 (Codex Ceviz D3, 05.11.2026): iki odalı Channex rezervasyonu iki kayda bölündü (#42/#43, aynı misafir ve tarih,
    // ikisi de 2 yetişkin). #42 elle 2 → 1 yapılınca detay 1 gösterdi; listede 2 okundu. Liste ve detay aynı alanı
    // (Reservation.GuestCount) okur: düzenlenen satır 1, kardeş satır 2 kalır; iptal sonrası da değişmez.
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Edited_adult_count_of_a_split_channel_booking_reaches_the_list_and_survives_cancellation()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var tenant = Guid.NewGuid();
        var checkIn = DateTime.Today.AddDays(30);
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            platform.Tenants.Add(new Tenant { Id = tenant, Slug = "split", Name = "Split", IsActive = true });
            await platform.SaveChangesAsync();

            int edited, sibling;
            await using (var hotel = new ApplicationDbContext(options, new TestTenant(tenant)))
            {
                var first = Booking(await RoomAsync(hotel), checkIn, checkIn.AddDays(2), ReservationStatus.Confirmed,
                    total: 5000, name: "OFL Test", externalId: "channex:prop:booking:0");
                var second = Booking(await RoomAsync(hotel), checkIn, checkIn.AddDays(2), ReservationStatus.Confirmed,
                    total: 5000, name: "OFL Test", externalId: "channex:prop:booking:1");
                hotel.Reservations.AddRange(first, second);
                await hotel.SaveChangesAsync();
                (edited, sibling) = (first.Id, second.Id);
            }

            await using (var editing = new ApplicationDbContext(options, new TestTenant(tenant)))
            {
                var service = Service(editing, tenant);
                var edit = (await service.GetForEditAsync(edited))!;
                Assert.Equal(2, edit.GuestCount);
                edit.GuestCount = 1;
                edit.IsAdminOverride = true;
                var (ok, error) = await service.UpdateReservationAsync(edit);
                Assert.True(ok, error);
            }

            async Task<(int Edited, int Sibling, int Detail)> ReadAsync()
            {
                await using var read = new ApplicationDbContext(options, new TestTenant(tenant));
                var service = Service(read, tenant);
                var rows = (await service.GetFilteredReservationsAsync(new ReservationFilterDto { PageSize = 100 })).Items;
                Assert.NotEqual(rows.Single(r => r.Id == edited).RoomCode, rows.Single(r => r.Id == sibling).RoomCode);
                return (rows.Single(r => r.Id == edited).GuestCount, rows.Single(r => r.Id == sibling).GuestCount,
                    (await service.GetConfirmationAsync(edited))!.GuestCount);
            }

            Assert.Equal((1, 2, 1), await ReadAsync());

            await using (var cancelling = new ApplicationDbContext(options, new TestTenant(tenant)))
            {
                var service = Service(cancelling, tenant);
                Assert.True((await service.UpdateStatusAsync(edited, ReservationStatus.Cancelled)).Success);
                Assert.True((await service.UpdateStatusAsync(sibling, ReservationStatus.Cancelled)).Success);
            }

            Assert.Equal((1, 2, 1), await ReadAsync());
        }
        finally
        {
            await platform.Database.EnsureDeletedAsync();
        }
    }

    // ===== YARDIMCILAR =====

    private static async Task<int> RoomAsync(ApplicationDbContext db)
    {
        var room = new Room { Name = "Oda", RoomCode = Guid.NewGuid().ToString("N")[..8], Capacity = 4, BasePrice = 1000, IsActive = true };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        return room.Id;
    }

    private static Reservation Booking(int roomId, DateTime checkIn, DateTime checkOut, ReservationStatus status,
        decimal total = 2000, decimal paid = 0, string name = "Misafir", string? externalId = null) => new()
    {
        RoomId = roomId, CheckInDate = checkIn, CheckOutDate = checkOut, GuestName = name, GuestCount = 2, Status = status,
        Currency = "TL", TotalPrice = total, PaidAmount = paid, PaymentMethod = PaymentMethods.Cash, ExternalId = externalId
    };

    private static ReservationService Service(ApplicationDbContext db, Guid tenant)
    {
        var rooms = new RoomRepository(db);
        var cache = new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), new TestTenant(tenant));
        return new ReservationService(new ReservationRepository(db), rooms, new RoomPricingService(new RoomPricingRepository(db), rooms),
            new BlockedDateService(db, cache), new KeyTranslator(), new ExtraServiceService(db), cache, db);
    }

    private static ClaimsPrincipal Principal(string role) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "kullanici"), new Claim(ClaimTypes.Role, role)], "test"));

    private static ReservationManagementController Management(IReservationService reservations, ClaimsPrincipal user, bool ajax)
    {
        var controller = new ReservationManagementController(
            reservations,
            Stub.For<IRoomService>(m => m.Name == nameof(IRoomService.GetAllActiveRoomsAsync)
                ? Task.FromResult<IEnumerable<RoomListDto>>([])
                : throw new InvalidOperationException(m.Name)),
            Stub.For<IRoomPricingService>(m => throw new InvalidOperationException(m.Name)),
            Stub.For<IReservationNotificationService>(_ => Task.CompletedTask),
            Stub.For<ISiteSettingService>(m => throw new InvalidOperationException(m.Name)),
            Stub.For<IReservationExcelExportService>(m => throw new InvalidOperationException(m.Name)),
            Stub.For<IPaymentManagementService>(m => throw new InvalidOperationException(m.Name)),
            Stub.For<IPermissionService>(_ => Task.FromResult(false)));
        var http = new DefaultHttpContext { User = user };
        if (ajax) http.Request.Headers["X-Requested-With"] = "XMLHttpRequest";
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.Url = new UrlHelper(new ActionContext(http, new RouteData(), new ActionDescriptor()));
        controller.TempData = new TempDataDictionary(http, Stub.For<ITempDataProvider>(_ => new Dictionary<string, object>()));
        return controller;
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

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}
