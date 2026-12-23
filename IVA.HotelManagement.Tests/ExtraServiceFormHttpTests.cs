using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    private const string ExtraIndex = "/Admin/ExtraService";
    private static string ExtraRoom(int room) => ExtraIndex + "/RoomAssign/" + room;
    private static Dictionary<string, string> ExtraCatalogForm(string name = "Synthetic transfer", string? back = null) => new()
    {
        ["PricingType"] = "2", ["IsActive"] = "true", ["SortOrder"] = "0", ["IconClass"] = "bi bi-car-front",
        ["Translations[0].LanguageCode"] = "tr", ["Translations[0].Name"] = name,
        ["Translations[1].LanguageCode"] = "en", ["Translations[1].Name"] = "",
        ["Translations[2].LanguageCode"] = "ar", ["Translations[2].Name"] = "", ["returnUrl"] = back ?? ""
    };
    private static async Task ExtraModule(IsolatedSaasHost host, Hotel hotel)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(hotel.Id, "Synthetic extras", [ModuleKeys.ExtraServices]);
    }
    private static async Task<List<(int Id, string Name)>> ExtraCatalog(IsolatedSaasHost host, Hotel hotel)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        return (await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().ExtraServices.OrderBy(x => x.Id).ToListAsync())
            .Select(x => (x.Id, x.Name)).ToList();
    }
    private static string ExtraLink(string html, string path)
    {
        var links = Regex.Matches(html, "href=\"([^\"]+)\"").Select(m => WebUtility.HtmlDecode(m.Groups[1].Value));
        return links.First(x => x.StartsWith(path, StringComparison.Ordinal));
    }
    private static async Task<int> SeedExtra(IsolatedSaasHost host, Hotel hotel, bool active = true)
    {
        await using var scope = host.Services.CreateAsyncScope(); await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var extra = new ExtraService { Name = "Synthetic " + hotel.Host, PricingType = ExtraServicePricingType.FixedPerReservation, IsActive = active };
        db.ExtraServices.Add(extra); await db.SaveChangesAsync(); return extra.Id;
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task GrantedOnlinePaymentWithUnconfiguredProviderIsHiddenFromGuests()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true); var hotel = await HotelAsync(host, "card-unready");
        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(hotel.Id, "Synthetic card", [ModuleKeys.OnlinePayment]);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            Assert.True(await scope.ServiceProvider.GetRequiredService<IModuleService>().IsEnabledAsync(ModuleKeys.OnlinePayment));
            await scope.ServiceProvider.GetRequiredService<ISiteSettingService>().SetValueAsync("payment_bank_iban", "TR000000000000000000000000");
        }
        using var guest = host.Client(hotel.Host);
        var page = await IsolatedSaasHost.PageAsync(guest, "/Reservation/Create");
        Assert.Contains("value=\"BankTransfer\"", page);
        Assert.DoesNotContain("value=\"CreditCard\"", page);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ReservationWizardHidesExtrasStepUntilAnActiveServiceIsAssignedToARoom()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true); var hotel = await HotelAsync(host, "extra-wizard"); await ExtraModule(host, hotel);
        using var guest = host.Client(hotel.Host);
        var extra = await SeedExtra(host, hotel);

        var unassigned = await IsolatedSaasHost.PageAsync(guest, "/Reservation/Create");
        Assert.False(IsolatedSaasHost.WizardConfig(unassigned).GetProperty("hasExtras").GetBoolean());
        Assert.Matches("<li class=\"rw-step-item\" hidden(=\"[^\"]*\")?>\\s*<button[^>]*data-step=\"2\"", unassigned);

        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.RoomExtraServices.Add(new RoomExtraService { RoomId = hotel.Room, ExtraServiceId = extra, Price = 10m });
            await db.SaveChangesAsync();
        }
        var assigned = await IsolatedSaasHost.PageAsync(guest, "/Reservation/Create");
        Assert.True(IsolatedSaasHost.WizardConfig(assigned).GetProperty("hasExtras").GetBoolean());
        Assert.DoesNotMatch("<li class=\"rw-step-item\" hidden", assigned);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ExtraServiceFormHttpRoomCatalogCreateEditDeletePreservesSafeReturnAndShowsValidation()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true); var hotel = await HotelAsync(host, "extra-flow"); await ExtraModule(host, hotel);
        using var owner = host.Client(hotel.Host); await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        var back = $"/Admin/RoomManagement/Edit/{hotel.Room}";
        var roomPage = await IsolatedSaasHost.PageAsync(owner, ExtraRoom(hotel.Room));
        var list = ExtraLink(roomPage, ExtraIndex + "?");
        Assert.Contains(Uri.EscapeDataString(back), list);
        var index = await IsolatedSaasHost.PageAsync(owner, list); Assert.Contains($"href=\"{back}\"", index);
        var create = ExtraLink(index, ExtraIndex + "/Create");
        Assert.Equal(back, IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(owner, create), "returnUrl"));
        using (var csrf = await owner.PostAsync(create, new FormUrlEncodedContent(ExtraCatalogForm(back: back)))) Assert.Equal(HttpStatusCode.BadRequest, csrf.StatusCode);
        foreach (var change in new[] { "blank", "long-tr", "long-description", "enum", "sort", "duplicate", "translation-description" })
        {
            var bad = ExtraCatalogForm(back: back);
            if (change == "blank") bad["Translations[0].Name"] = "";
            if (change == "long-tr") bad["Translations[0].Name"] = new string('ğ', 101);
            if (change == "long-description") bad["Translations[0].Description"] = new string('ş', 501);
            if (change == "enum") bad["PricingType"] = "99";
            if (change == "sort") bad["SortOrder"] = "-1";
            if (change == "duplicate") bad["Translations[1].LanguageCode"] = "tr";
            if (change == "translation-description") bad["Translations[1].Description"] = "No name";
            using var rejected = await IsolatedSaasHost.PostAsync(owner, create, create, bad);
            Assert.Equal(HttpStatusCode.OK, rejected.StatusCode); var html = await rejected.Content.ReadAsStringAsync();
            Assert.Contains("validation-summary-errors", html); Assert.Contains("role=\"alert\"", html);
            Assert.Equal(back, IsolatedSaasHost.Input(html, "returnUrl")); Assert.Empty(await ExtraCatalog(host, hotel));
        }
        using (var saved = await IsolatedSaasHost.PostAsync(owner, create, create, ExtraCatalogForm(back: back)))
        { Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode); list = saved.Headers.Location!.OriginalString; Assert.Contains(Uri.EscapeDataString(back), list); }
        var row = Assert.Single(await ExtraCatalog(host, hotel)); index = await IsolatedSaasHost.PageAsync(owner, list);
        var edit = ExtraLink(index, ExtraIndex + "/Edit/" + row.Id);
        var invalid = ExtraCatalogForm("", back);
        using (var rejected = await IsolatedSaasHost.PostAsync(owner, edit, edit, invalid))
        { Assert.Equal(HttpStatusCode.OK, rejected.StatusCode); var html = await rejected.Content.ReadAsStringAsync(); Assert.Contains("validation-summary-errors", html); Assert.Equal(back, IsolatedSaasHost.Input(html, "returnUrl")); }
        Assert.Equal(row.Name, Assert.Single(await ExtraCatalog(host, hotel)).Name);
        using (var saved = await IsolatedSaasHost.PostAsync(owner, edit, edit, ExtraCatalogForm("Updated transfer", back))) Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Equal("Updated transfer", Assert.Single(await ExtraCatalog(host, hotel)).Name);
        var delete = ExtraIndex + "/Delete/" + row.Id + "?returnUrl=" + Uri.EscapeDataString(back);
        using (var removed = await IsolatedSaasHost.PostAsync(owner, list, delete, new()))
        { Assert.Equal(HttpStatusCode.Redirect, removed.StatusCode); Assert.Contains(Uri.EscapeDataString(back), removed.Headers.Location!.OriginalString); }
        Assert.Empty(await ExtraCatalog(host, hotel));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ExtraServiceFormHttpUnsafeReturnCannotEscapePanelAndEncodedHtmlRemainsInert()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true); var hotel = await HotelAsync(host, "extra-return"); await ExtraModule(host, hotel);
        using var owner = host.Client(hotel.Host); await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        foreach (var bad in new[] { "https://other.example/", "//other.example/", "/Admin/../Account", "/Admin/%252e%252e/Account", "/Administrator", "/Admin/%2f%2fother.example" })
        {
            var url = ExtraIndex + "/Create?returnUrl=" + Uri.EscapeDataString(bad);
            var html = await IsolatedSaasHost.PageAsync(owner, url); Assert.Equal("/Admin", IsolatedSaasHost.Input(html, "returnUrl"));
            using var invalid = await IsolatedSaasHost.PostAsync(owner, url, url, ExtraCatalogForm("", bad));
            Assert.Equal("/Admin", IsolatedSaasHost.Input(await invalid.Content.ReadAsStringAsync(), "returnUrl"));
        }
        var safe = "/Admin/RoomManagement?filter=\"><script>alert(1)</script>#room";
        var page = await IsolatedSaasHost.PageAsync(owner, ExtraIndex + "/Create?returnUrl=" + Uri.EscapeDataString(safe));
        Assert.DoesNotContain("<script>alert(1)</script>", page); Assert.Equal(safe, IsolatedSaasHost.Input(page, "returnUrl"));
        Assert.Empty(await ExtraCatalog(host, hotel));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ExtraServiceFormHttpAssignmentRejectsInvalidAmountsAndServicesThenPersistsExactPrice()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true); var hotel = await HotelAsync(host, "extra-prices"); var foreign = await HotelAsync(host, "extra-foreign"); await ExtraModule(host, hotel);
        var id = await SeedExtra(host, hotel); var inactive = await SeedExtra(host, hotel, false); var other = await SeedExtra(host, foreign);
        using var owner = host.Client(hotel.Host); await IsolatedSaasHost.LoginAsync(owner, hotel.Email); var room = ExtraRoom(hotel.Room);
        foreach (var bad in new[] { "", "invalid", "12,35", "-1", "1.001", "10000000000000000", "1e2" })
        {
            using var response = await IsolatedSaasHost.PostAsync(owner, room, room, new() { ["extraServiceId"] = id.ToString(), ["price"] = bad });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode); Assert.Contains("validation-summary-errors", await response.Content.ReadAsStringAsync());
        }
        foreach (var badId in new[] { inactive, other, int.MaxValue })
        {
            using var response = await IsolatedSaasHost.PostAsync(owner, room, room, new() { ["extraServiceId"] = badId.ToString(), ["price"] = "12.35" });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode); Assert.Contains("Aktif bir ek hizmet", WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
        }
        await using (var scope = host.Services.CreateAsyncScope()) Assert.Empty(await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().RoomExtraServices.IgnoreQueryFilters().ToListAsync());
        using (var saved = await IsolatedSaasHost.PostAsync(owner, room, room, new() { ["extraServiceId"] = id.ToString(), ["price"] = "12.35" })) Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        int assignment;
        await using (var scope = host.Services.CreateAsyncScope()) { await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id); var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var row = await db.RoomExtraServices.SingleAsync(); assignment = row.Id; Assert.Equal(12.35m, row.Price); }
        var update = ExtraIndex + "/RoomAssignUpdate";
        using (var bad = await IsolatedSaasHost.PostAsync(owner, room, update, new() { ["roomId"] = hotel.Room.ToString(), ["roomExtraServiceId"] = assignment.ToString(), ["price"] = "12,35" })) Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        using (var saved = await IsolatedSaasHost.PostAsync(owner, room, update, new() { ["roomId"] = hotel.Room.ToString(), ["roomExtraServiceId"] = assignment.ToString(), ["price"] = "55.20" })) Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope()) { await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id); Assert.Equal(55.20m, (await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().RoomExtraServices.SingleAsync()).Price); }
        using (var removed = await IsolatedSaasHost.PostAsync(owner, room, ExtraIndex + "/RoomAssignRemove", new() { ["roomId"] = hotel.Room.ToString(), ["roomExtraServiceId"] = assignment.ToString() })) Assert.Equal(HttpStatusCode.Redirect, removed.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope()) Assert.Empty(await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().RoomExtraServices.IgnoreQueryFilters().ToListAsync());
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ExtraServiceFormHttpAssignmentOwnershipAndBusyGateRenderWithoutMutation()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true); var a = await HotelAsync(host, "extra-busy"); var b = await HotelAsync(host, "extra-other"); await ExtraModule(host, a);
        var id = await SeedExtra(host, a); int assignment, secondRoom;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id); var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var room = new Room { RoomCode = "202", Name = "Synthetic second", Capacity = 2, BaseGuestCount = 2, BasePrice = 100 }; db.Rooms.Add(room); await db.SaveChangesAsync(); secondRoom = room.Id;
            await scope.ServiceProvider.GetRequiredService<IExtraServiceService>().AssignToRoomAsync(a.Room, id, 10); assignment = (await db.RoomExtraServices.SingleAsync()).Id;
        }
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email); var page = ExtraRoom(a.Room);
        foreach (var roomId in new[] { secondRoom, b.Room })
        foreach (var action in new[] { "RoomAssignUpdate", "RoomAssignRemove" })
        { using var denied = await IsolatedSaasHost.PostAsync(owner, page, ExtraIndex + "/" + action, new() { ["roomId"] = roomId.ToString(), ["roomExtraServiceId"] = assignment.ToString(), ["price"] = "99" }); Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode); }
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(ExtraRoom(b.Room))).StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id); var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await using var gate = new ChannexDatabaseLock(db); await gate.AcquireAsync(CancellationToken.None);
            foreach (var action in new[] { "RoomAssignUpdate", "RoomAssignRemove" })
            {
                using var busy = await IsolatedSaasHost.PostAsync(owner, page, ExtraIndex + "/" + action, new() { ["roomId"] = a.Room.ToString(), ["roomExtraServiceId"] = assignment.ToString(), ["price"] = "99" });
                Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode); Assert.Equal("text/html", busy.Content.Headers.ContentType!.MediaType); Assert.Contains("validation-summary-errors", await busy.Content.ReadAsStringAsync());
            }
            Assert.Equal(10m, (await db.RoomExtraServices.AsNoTracking().SingleAsync()).Price);
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ExtraServiceFormHttpModuleRoleMembershipAndReadOnlyLicenseStillBlockWrites()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true); var a = await HotelAsync(host, "extra-access"); await ExtraModule(host, a);
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email); var create = ExtraIndex + "/Create";
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Staff);
        using (var denied = await owner.GetAsync(create)) { Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode); Assert.Contains("AccessDenied", denied.Headers.Location!.OriginalString); }
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Administrator); await IsolatedSaasHost.PageAsync(owner, create);
        await using (var scope = host.Services.CreateAsyncScope()) await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(a.Id, "Synthetic off", []);
        using (var open = await owner.GetAsync(create)) Assert.Equal(HttpStatusCode.OK, open.StatusCode); // Ek hizmetler her pakette açıktır.
        await ExtraModule(host, a);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var platform = await db.Users.SingleAsync(u => u.Email == IsolatedSaasHost.PlatformEmail);
            await scope.ServiceProvider.GetRequiredService<TenantSubscriptionService>().UpdateAsync(a.Id,
                new(DateOnly.FromDateTime(DateTime.Today).AddDays(-40), DateOnly.FromDateTime(DateTime.Today).AddDays(-20), 1000, SubscriptionState.Active, 0, "Synthetic expired"), platform.Id);
        }
        using (var denied = await IsolatedSaasHost.PostAsync(owner, create, create, ExtraCatalogForm())) Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Empty(await ExtraCatalog(host, a));
        await MembershipAsync(host, a, TenantRole.Administrator, false);
        using var revoked = await owner.GetAsync(create); Assert.NotEqual(HttpStatusCode.OK, revoked.StatusCode);
    }
}
