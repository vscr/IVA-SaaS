using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Controllers.Admin;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 14.11.2026: panelden çok odalı rezervasyon. Bütün odalar aynı tarih ve misafirle tek seferde (hepsi ya da hiçbiri)
// kaydedilir — misafir sitesinin grup yolu (CreateBookingAsync, ortak misafir bağlantısı) ve tek grup e-postası
// (NotifyGroupReservationAsync). İlk oda kartı eski tek odalı alanlarla gelir; tek odalı kayıt eskisi gibi kalır.
public sealed class ReservationCreateMultiRoomTests
{
    private const string Create = "/Admin/ReservationManagement/Create";
    private static DateTime Day => DateTime.Today.AddDays(70);

    [Theory]
    [InlineData(1000.01, new[] { 3000.0, 1000.0, 2000.0 }, new[] { 500.01, 166.67, 333.33 })]
    [InlineData(100, new[] { 1.0, 1.0, 1.0 }, new[] { 33.33, 33.33, 33.34 })]
    [InlineData(90, new[] { 0.0, 0.0 }, new[] { 45.0, 45.0 })]
    [InlineData(0, new[] { 100.0, 200.0 }, new[] { 0.0, 0.0 })]
    [InlineData(20.25, new[] { 346.0, 500.0 }, new[] { 8.28, 11.97 })]
    public void PaidAmountIsSplitByRoomTotalsAndSumsExactly(double amount, double[] totals, double[] expected)
    {
        var shares = ReservationManagementController.SplitByTotals((decimal)amount, totals.Select(t => (decimal)t).ToList());
        Assert.Equal(expected.Select(e => (decimal)e), shares);
        Assert.Equal((decimal)amount, shares.Sum());
    }

    [Fact]
    public void FormPostsTheFirstCardWithTheSingleRoomFieldsAndOthersAsExtraRooms()
    {
        var web = Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web");
        var view = File.ReadAllText(Path.Combine(web, "Views", "Admin", "Reservations", "Create.cshtml"));
        Assert.Contains("await RoomCard(i, i == 0 ? \"\" : $\"ExtraRooms[{i - 1}].\"", view);
        Assert.Contains("name=\"@(prefix)TotalPrice\"", view);
        Assert.Contains("<template id=\"roomCardTemplate\">", view);
        var script = File.ReadAllText(Path.Combine(web, "wwwroot", "js", "reservation-create.js"));
        Assert.Contains("const prefix = index === 0 ? '' : `ExtraRooms[${index - 1}].`;", script);
        Assert.Equal(ReservationManagementController.ExtraRoomsPrefix, "ExtraRooms");
    }

    private sealed record Hotel(Guid Id, string Host, string Email, int[] Rooms);

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task MultiRoomCreatesEveryRoomWithOneGroupLinkOneGroupMailAndSplitPrepayment()
    {
        var notices = new Notices();
        await using var host = await IsolatedSaasHost.StartAsync(configureServices: services =>
            services.AddSingleton<IReservationNotificationService>(notices));
        var hotel = await HotelAsync(host, "cok-oda");
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        var (a, b, c) = (hotel.Rooms[0], hotel.Rooms[1], hotel.Rooms[2]);

        // Takvimden gelen oda seçili kart olur; diğerleri "+ oda" seçeneği.
        var page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, $"{Create}?roomId={a}&checkIn={Day:yyyy-MM-dd}&checkOut={Day.AddDays(3):yyyy-MM-dd}"));
        Assert.Equal(a.ToString(), IsolatedSaasHost.Input(page, "RoomId"));
        Assert.Single(Regex.Matches(page, "data-room-card data-room-id=\"[1-9]\\d*\"")); // şablon kartı (0) hariç
        Assert.Matches($"data-add-room=\"{a}\"[^>]*hidden", page);
        Assert.Matches($"data-add-room=\"{b}\"[^>]*>", page);
        Assert.DoesNotMatch($"data-add-room=\"{b}\"[^>]*hidden", page);

        // Odaların durumu (tarihe göre): müsait / dolu / takvimde kapalı.
        var availability = await owner.GetStringAsync($"/Admin/ReservationManagement/RoomAvailability?checkIn={Day:yyyy-MM-dd}&checkOut={Day.AddDays(3):yyyy-MM-dd}");
        Assert.Contains($"{{\"id\":{a},\"state\":\"ok\"}}", availability);

        var form = Form(a, b, c, paid: "1000.01");
        string location;
        using (var saved = await IsolatedSaasHost.PostAsync(owner, Create, Create, form))
        {
            Assert.True(saved.StatusCode == HttpStatusCode.Redirect, WebUtility.HtmlDecode(await saved.Content.ReadAsStringAsync()));
            location = saved.Headers.Location!.OriginalString;
        }

        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var rows = await db.Reservations.AsNoTracking().OrderBy(r => r.Id).ToListAsync();
        Assert.Equal([a, b, c], rows.Select(r => r.RoomId));
        Assert.Single(rows.Select(r => r.GuestAccessToken).Distinct());
        Assert.False(string.IsNullOrEmpty(rows[0].GuestAccessToken));
        Assert.All(rows, r =>
        {
            Assert.Equal("Grup Misafir", r.GuestName); Assert.Equal("grup@example.test", r.GuestEmail);
            Assert.Equal(Day, r.CheckInDate); Assert.Equal(Day.AddDays(3), r.CheckOutDate);
            Assert.Equal(ReservationStatus.Confirmed, r.Status); Assert.Equal(ReservationSources.Direct, r.Source);
            Assert.Equal(PaymentMethods.Cash, r.PaymentMethod); Assert.Equal("TL", r.Currency); Assert.Equal("Grup notu", r.Notes);
        });
        Assert.Equal([3000m, 1000m, 2000m], rows.Select(r => r.TotalPrice));
        Assert.Equal([2, 1, 2], rows.Select(r => r.GuestCount));
        Assert.Equal([500.01m, 166.67m, 333.33m], rows.Select(r => r.PaidAmount));
        Assert.Equal(1000.01m, rows.Sum(r => r.PaidAmount));

        // Tek grup e-postası; oda başına ayrı "yeni rezervasyon" bildirimi yok.
        var group = Assert.Single(notices.Groups);
        Assert.Equal(rows.Select(r => r.Id), group);
        Assert.Empty(notices.Singles);

        // Listeye grubun ilk satırıyla döner; bildirim bütün kodları yazar.
        Assert.Equal($"/Admin/ReservationManagement#res-{rows[0].Id}", location);
        var list = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, location.Split('#')[0]));
        var toast = Assert.Single(ToastNotificationTests.Toasts(list), t => t.Type == "success");
        Assert.Equal($"3 odalı rezervasyon oluşturuldu: #RES-{rows[0].Id:D5}, #RES-{rows[1].Id:D5}, #RES-{rows[2].Id:D5}", toast.Text);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task MultiRoomIsAllOrNothingKeepsEveryCardAndSingleRoomStaysAsBefore()
    {
        var notices = new Notices();
        await using var host = await IsolatedSaasHost.StartAsync(configureServices: services =>
            services.AddSingleton<IReservationNotificationService>(notices));
        var hotel = await HotelAsync(host, "cok-oda-ret");
        var other = await HotelAsync(host, "cok-oda-diger");
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        var (a, b, c) = (hotel.Rooms[0], hotel.Rooms[1], hotel.Rooms[2]);

        // Tek oda: eski alanlar, eski yol (tek kayıt, tek "yeni rezervasyon" bildirimi, grup bağlantısı yok).
        var single = Form(a, b, c, paid: "0"); foreach (var key in single.Keys.Where(k => k.StartsWith("ExtraRooms")).ToList()) single.Remove(key);
        single["RoomId"] = b.ToString(); single["GuestName"] = "Tek Oda";
        using (var saved = await IsolatedSaasHost.PostAsync(owner, Create, Create, single))
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        var singleId = Assert.Single(notices.Singles);
        Assert.Empty(notices.Groups);
        Assert.Equal(1, await CountAsync(host, hotel));

        // B dolu: hiçbir oda kaydedilmez; hata B'nin kartında, bütün kartlar girilen değerlerle geri gelir.
        using (var rejected = await IsolatedSaasHost.PostAsync(owner, Create, Create, Form(a, b, c, paid: "500")))
        {
            Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
            var page = WebUtility.HtmlDecode(await rejected.Content.ReadAsStringAsync());
            Assert.Matches($"<article class=\"rc-room has-error\" data-room-card data-room-id=\"{b}\"[\\s\\S]*?bu tarihlerde dolu\\.", page);
            Assert.Equal(a.ToString(), IsolatedSaasHost.Input(page, "RoomId"));
            Assert.Equal(b.ToString(), IsolatedSaasHost.Input(page, "ExtraRooms[0].RoomId"));
            Assert.Equal(c.ToString(), IsolatedSaasHost.Input(page, "ExtraRooms[1].RoomId"));
            Assert.Equal("3000", IsolatedSaasHost.Input(page, "TotalPrice"));
            Assert.Equal("1000", IsolatedSaasHost.Input(page, "ExtraRooms[0].TotalPrice"));
            Assert.Equal("2000", IsolatedSaasHost.Input(page, "ExtraRooms[1].TotalPrice"));
            Assert.Equal("500", IsolatedSaasHost.Input(page, "PaidAmount"));
            Assert.Equal("Grup Misafir", IsolatedSaasHost.Input(page, "GuestName"));
            Assert.Contains("data-preserve-price=\"true\"", page);
        }
        Assert.Equal(1, await CountAsync(host, hotel));

        // Aynı oda iki kez; başka otelin odası; odanın kişi sınırı ve eksik çocuk yaşı: hepsi kendi kartında.
        var duplicate = Form(a, a, c, paid: "0"); duplicate["CheckInDate"] = Day.AddDays(10).ToString("yyyy-MM-dd"); duplicate["CheckOutDate"] = Day.AddDays(12).ToString("yyyy-MM-dd");
        await RejectedAsync(owner, duplicate, "zaten seçili; aynı oda iki kez eklenemez.");
        var foreign = Form(a, other.Rooms[0], c, paid: "0"); foreign["CheckInDate"] = duplicate["CheckInDate"]; foreign["CheckOutDate"] = duplicate["CheckOutDate"];
        var foreignPage = await RejectedAsync(owner, foreign, "Seçilen oda bulunamadı.");
        Assert.DoesNotMatch($"data-room-id=\"{other.Rooms[0]}\"", foreignPage); // başka otelin odası kart olmaz
        var people = Form(a, b, c, paid: "0"); people["CheckInDate"] = duplicate["CheckInDate"]; people["CheckOutDate"] = duplicate["CheckOutDate"];
        people["ExtraRooms[0].GuestCount"] = "5"; people["ExtraRooms[1].ChildCount"] = "1"; people["Notes"] = new string('ş', 1001);
        var peoplePage = await RejectedAsync(owner, people, "Bu oda maksimum 2 kişiliktir.");
        Assert.Matches($"data-room-id=\"{b}\"[\\s\\S]*?Bu oda maksimum 2 kişiliktir\\.[\\s\\S]*?data-room-id=\"{c}\"", peoplePage);
        Assert.Matches($"data-room-id=\"{c}\"[\\s\\S]*?Her çocuğun yaşını seçin\\.", peoplePage);
        Assert.Matches("<details class=\"rc-section\" id=\"reservation-create-notes\" data-section=\"notes\" open>", peoplePage);
        Assert.Equal("5", Regex.Match(peoplePage, "name=\"ExtraRooms\\[0\\]\\.GuestCount\">[\\s\\S]*?selected=\"selected\"[^>]*>(\\d)</option>").Groups[1].Value);
        Assert.Equal(1, await CountAsync(host, hotel));
        Assert.Empty(notices.Groups);

        // Kalış kuralı gruptaki bir odaya uyuyorsa tek onay kutusu bütün grubu kapsar.
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            Assert.True((await scope.ServiceProvider.GetRequiredService<IStayRuleService>()
                .SetMinStayAsync([c], Day.AddDays(20), Day.AddDays(25), 3)).Success);
        }
        var rule = Form(a, c, null, paid: "0"); rule["CheckInDate"] = Day.AddDays(20).ToString("yyyy-MM-dd"); rule["CheckOutDate"] = Day.AddDays(22).ToString("yyyy-MM-dd");
        var rulePage = await RejectedAsync(owner, rule, "en az 3 gece kuralı var.");
        Assert.Contains("name=\"confirmStayRules\"", rulePage);
        rule["confirmStayRules"] = "true";
        using (var saved = await IsolatedSaasHost.PostAsync(owner, Create, Create, rule))
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Equal(3, await CountAsync(host, hotel));
        Assert.Equal(2, Assert.Single(notices.Groups).Count);
        Assert.Equal(singleId, Assert.Single(notices.Singles));
    }

    private static async Task<string> RejectedAsync(HttpClient owner, Dictionary<string, string> form, string message)
    {
        using var rejected = await IsolatedSaasHost.PostAsync(owner, Create, Create, form);
        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        var page = WebUtility.HtmlDecode(await rejected.Content.ReadAsStringAsync());
        Assert.Contains(message, page);
        Assert.DoesNotContain("The value", page);
        return page;
    }

    private static Dictionary<string, string> Form(int first, int second, int? third, string paid)
    {
        var form = new Dictionary<string, string>
        {
            ["RoomId"] = first.ToString(), ["GuestCount"] = "2", ["ChildCount"] = "0", ["TotalPrice"] = "3000",
            ["ExtraRooms[0].RoomId"] = second.ToString(), ["ExtraRooms[0].GuestCount"] = "1", ["ExtraRooms[0].ChildCount"] = "0",
            ["ExtraRooms[0].TotalPrice"] = "1000",
            ["CheckInDate"] = Day.ToString("yyyy-MM-dd"), ["CheckOutDate"] = Day.AddDays(3).ToString("yyyy-MM-dd"),
            ["GuestName"] = "Grup Misafir", ["GuestPhone"] = "05551112233", ["GuestEmail"] = "grup@example.test",
            ["Source"] = ReservationSources.Direct, ["PaymentMethod"] = PaymentMethods.Cash,
            ["Status"] = ((int)ReservationStatus.Confirmed).ToString(), ["Currency"] = "TL", ["PaidAmount"] = paid,
            ["Notes"] = "Grup notu"
        };
        if (third is int room)
        {
            form["ExtraRooms[1].RoomId"] = room.ToString(); form["ExtraRooms[1].GuestCount"] = "2";
            form["ExtraRooms[1].ChildCount"] = "0"; form["ExtraRooms[1].TotalPrice"] = "2000";
        }
        return form;
    }

    private static async Task<int> CountAsync(IsolatedSaasHost host, Hotel hotel)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Reservations.CountAsync();
    }

    private static async Task<Hotel> HotelAsync(IsolatedSaasHost host, string slug)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var result = await sp.GetRequiredService<TenantOnboardingService>().CreateAsync(
            slug, "Synthetic " + slug, slug + "@example.test", IsolatedSaasHost.Password, "Synthetic Owner");
        var catalog = sp.GetRequiredService<TenantCatalogService>();
        var domain = await catalog.AddDomainAsync(result.Tenant.Id, slug + ".localhost");
        await catalog.VerifyDomainAsync(result.Tenant.Id, domain.Id);
        await catalog.SetActiveAsync(result.Tenant.Id, true);
        await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(result.Tenant.Id);
        await sp.GetRequiredService<ISiteSettingService>().SetValueAsync("setup_completed", "true");
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var rooms = Enumerable.Range(1, 3).Select(i => new Room
        {
            Name = $"Bungalov {i} {slug}", RoomCode = "B" + i, IsActive = true, Capacity = 2, BaseGuestCount = 2, BasePrice = 1000, MaxChildren = 1
        }).ToList();
        db.Rooms.AddRange(rooms);
        await db.SaveChangesAsync();
        return new(result.Tenant.Id, domain.Host, slug + "@example.test", rooms.Select(r => r.Id).ToArray());
    }

    private sealed class Notices : IReservationNotificationService
    {
        public List<int> Singles { get; } = [];
        public List<List<int>> Groups { get; } = [];
        public Task NotifyNewReservationAsync(int id, string? lang = null, bool isUpdate = false) { lock (Singles) Singles.Add(id); return Task.CompletedTask; }
        public Task NotifyGroupReservationAsync(List<int> ids, string? lang = null, bool isUpdate = false) { lock (Groups) Groups.Add(ids.ToList()); return Task.CompletedTask; }
        public Task NotifyStatusChangedAsync(int id, string oldStatus, string newStatus, string? lang = null) => Task.CompletedTask;
        public Task SendCheckInRemindersAsync() => Task.CompletedTask;
        public Task NotifyICalReservationAsync(int id, string source, bool cancelled) => Task.CompletedTask;
        public Task NotifyBookingBlockedDateAsync(string code, string room, DateTime start, DateTime end, string url) => Task.CompletedTask;
        public Task NotifyAgencyCancellationAsync(int reservationId) => Task.CompletedTask;
        public Task SendAgencyReservationNotificationAsync(string email, string agency, string room, DateTime start, DateTime end, string guest, int guests, bool breakfast, int id, bool autoConfirmed = false) => Task.CompletedTask;
    }
}
