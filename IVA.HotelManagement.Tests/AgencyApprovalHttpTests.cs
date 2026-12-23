using System.Net;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using Microsoft.AspNetCore.Identity;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AgencyApprovalHttpFormsUseCurrentGrantAndCorrectMessagesAndNotifications()
    {
        var notifications = new AgencyNotices();
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true, configureServices: services =>
        {
            services.AddSingleton<IReservationNotificationService>(notifications);
            services.AddSingleton(NotificationDeliveryTests.Stub.For<IMailConfigurationService>(_ => Task.FromResult(new SmtpSettings { AdminEmail = "synthetic@example.test" })));
        });
        var a = await HotelAsync(host, "agency-approval-a"); var b = await HotelAsync(host, "agency-approval-b");
        await EnableAgencyAsync(host, a); await EnableAgencyAsync(host, b);
        var aa = await SeedAgencyAsync(host, a, "Synthetic A", "0000000011", 700, false);
        var ba = await SeedAgencyAsync(host, b, "Synthetic B", "0000000011", 900, false);
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        var edit = $"/Admin/Agency/Edit/{aa.Id}"; var editPage = $"/Admin/Agency?id={aa.Id}"; // Acente A-a: POST adresi aynı, sayfa çekmece
        Assert.Contains("Talepleri otomatik onayla", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, editPage)));
        using var portal = host.Client(a.Host);
        using (var login = await IsolatedSaasHost.PostAsync(portal, "/Agency/Login", "/Agency/Login", new() { ["phone"] = "0000000011", ["password"] = IsolatedSaasHost.Password })) Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        var forged = AgencyForm(a.Room); forged["CanCreateConfirmedReservations"] = "true"; forged["Status"] = "Confirmed";
        using (var first = await IsolatedSaasHost.PostAsync(portal, "/Agency", "/Agency/Reserve", forged)) Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        Assert.Contains("Talebiniz otele iletildi.", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(portal, "/Agency")));
        var id = 0;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var row = await db.Reservations.SingleAsync(); id = row.Id;
            Assert.Equal(ReservationStatus.Pending, row.Status); Assert.NotNull((await db.Agencies.SingleAsync()).LastLoginAt);
        }
        var definition = new Dictionary<string, string> { ["Name"] = "Synthetic A", ["IsActive"] = "true", ["CanCreateConfirmedReservations"] = "true", ["LastLoginAt"] = "2000-01-01" };
        using (var noCsrf = await owner.PostAsync(edit, new FormUrlEncodedContent(definition))) Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        using (var enabled = await IsolatedSaasHost.PostAsync(owner, editPage, edit, definition)) Assert.Equal(HttpStatusCode.Redirect, enabled.StatusCode);
        var list = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/Agency")); Assert.Contains("Otomatik onay", list); Assert.Contains("Son giriş", list); Assert.DoesNotContain("2000-01-01", list);
        using (var update = await IsolatedSaasHost.PostAsync(portal, "/Agency", $"/Agency/Update/{id}", AgencyForm(a.Room))) Assert.Equal(HttpStatusCode.Redirect, update.StatusCode);
        Assert.Contains("güncellendi ve onaylandı", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(portal, "/Agency")));
        var second = AgencyForm(a.Room); second["CheckInDate"] = Day.AddDays(5).ToString("yyyy-MM-dd"); second["CheckOutDate"] = Day.AddDays(7).ToString("yyyy-MM-dd");
        using (var created = await IsolatedSaasHost.PostAsync(portal, "/Agency", "/Agency/Reserve", second)) Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
        Assert.Contains("oluşturuldu ve onaylandı", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(portal, "/Agency")));
        definition.Remove("CanCreateConfirmedReservations");
        using (var disabled = await IsolatedSaasHost.PostAsync(owner, editPage, edit, definition)) Assert.Equal(HttpStatusCode.Redirect, disabled.StatusCode);
        using (var update = await IsolatedSaasHost.PostAsync(portal, "/Agency", $"/Agency/Update/{id}", AgencyForm(a.Room))) Assert.Equal(HttpStatusCode.Redirect, update.StatusCode);
        Assert.Contains("otel onayı yeniden bekleniyor", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(portal, "/Agency")));
        Assert.Equal(new[] { false, true, true, false }, notifications.Confirmed.ToArray());
        using (var foreign = await IsolatedSaasHost.PostAsync(owner, editPage, $"/Admin/Agency/Edit/{ba.Id}", definition)) Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode); // başka otelin acentesi
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var agencies = await db.Agencies.IgnoreQueryFilters().ToListAsync();
            Assert.False(agencies.Single(g => g.Id == ba.Id).CanCreateConfirmedReservations); Assert.Null(agencies.Single(g => g.Id == ba.Id).LastLoginAt);
            var rows = await db.Reservations.IgnoreQueryFilters().OrderBy(r => r.Id).ToListAsync(); Assert.Equal(2, rows.Count);
            Assert.Equal(ReservationStatus.Pending, rows.Single(r => r.Id == id).Status); Assert.Equal(ReservationStatus.Confirmed, rows.Single(r => r.Id != id).Status);
            Assert.All(rows, r => { Assert.Equal(a.Id, r.TenantId); Assert.Equal(0m, r.PaidAmount); }); Assert.Empty(await db.PaymentEntries.IgnoreQueryFilters().ToListAsync());
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AgencyApprovalHttpCreationValidationLastLoginAndModuleRoleLicenseBoundaries()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "agency-approval-roles"); await EnableAgencyAsync(host, a);
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        const string create = "/Admin/Agency/Create", createPage = "/Admin/Agency?new=1"; // Acente A-a: yeni acente çekmecede
        using (var invalid = await IsolatedSaasHost.PostAsync(owner, createPage, create, new() { ["Name"] = "", ["CanCreateConfirmedReservations"] = "true" })) Assert.Equal(HttpStatusCode.OK, invalid.StatusCode);
        using (var created = await IsolatedSaasHost.PostAsync(owner, createPage, create, new() { ["Name"] = "Synthetic via HTTP", ["IsActive"] = "true" })) Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
        int id;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var agency = await db.Agencies.SingleAsync(); id = agency.Id;
            Assert.False(agency.CanCreateConfirmedReservations); Assert.Null(agency.LastLoginAt);
            var agent = new AgencyUser { AgencyId = id, Name = "Synthetic agent", Phone = "0000000022" };
            agent.PasswordHash = new PasswordHasher<AgencyUser>().HashPassword(agent, IsolatedSaasHost.Password); db.AgencyUsers.Add(agent);
            (await db.Tenants.SingleAsync(t => t.Id == a.Id)).TimeZoneId = "Asia/Tokyo"; await db.SaveChangesAsync();
        }
        Assert.Contains("Henüz giriş yapmadı", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/Agency")));
        using var portal = host.Client(a.Host);
        using (var failed = await IsolatedSaasHost.PostAsync(portal, "/Agency/Login", "/Agency/Login", new() { ["phone"] = "unknown", ["password"] = IsolatedSaasHost.Password })) Assert.Equal(HttpStatusCode.OK, failed.StatusCode);
        Assert.Contains("Henüz giriş yapmadı", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/Agency")));
        using (var login = await IsolatedSaasHost.PostAsync(portal, "/Agency/Login", "/Agency/Login", new() { ["phone"] = "0000000022", ["password"] = IsolatedSaasHost.Password })) Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        DateTime stamp;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            stamp = (await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Agencies.SingleAsync()).LastLoginAt!.Value;
        }
        var page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/Agency")); Assert.Contains("Asia/Tokyo", page);
        Assert.Contains(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(stamp, DateTimeKind.Utc), TenantTimeZone.Resolve("Asia/Tokyo")).ToString("dd.MM.yyyy HH:mm"), page);
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Staff); using (var denied = await owner.GetAsync($"/Admin/Agency/Edit/{id}")) Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Administrator); await IsolatedSaasHost.PageAsync(owner, $"/Admin/Agency?id={id}");
        await using (var scope = host.Services.CreateAsyncScope()) await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(a.Id, "Synthetic off", []);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/Admin/Agency")).StatusCode); Assert.NotEqual(HttpStatusCode.NotFound, (await portal.GetAsync("/Agency")).StatusCode); // Acente portalı her pakette açıktır.
        await EnableAgencyAsync(host, a);
        var edit = $"/Admin/Agency/Edit/{id}"; var editPage = await IsolatedSaasHost.PageAsync(owner, $"/Admin/Agency?id={id}");
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var platform = await db.Users.SingleAsync(u => u.Email == IsolatedSaasHost.PlatformEmail);
            await scope.ServiceProvider.GetRequiredService<TenantSubscriptionService>().UpdateAsync(a.Id,
                new(DateOnly.FromDateTime(DateTime.Today).AddDays(-30), DateOnly.FromDateTime(DateTime.Today).AddDays(-20), 1000, SubscriptionState.Active, 0, "Synthetic expired"), platform.Id);
        }
        using (var denied = await owner.PostAsync(edit, new FormUrlEncodedContent(new Dictionary<string, string>
            { ["Name"] = "Forbidden grant", ["IsActive"] = "true", ["CanCreateConfirmedReservations"] = "true", ["__RequestVerificationToken"] = IsolatedSaasHost.Input(editPage, "__RequestVerificationToken") }))) Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        await using var verify = host.Services.CreateAsyncScope(); await verify.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
        var saved = await verify.ServiceProvider.GetRequiredService<ApplicationDbContext>().Agencies.SingleAsync(); Assert.False(saved.CanCreateConfirmedReservations); Assert.Equal("Synthetic via HTTP", saved.Name);
    }

    private sealed class AgencyNotices : IReservationNotificationService
    {
        public List<bool> Confirmed { get; } = [];
        public Task NotifyAgencyCancellationAsync(int reservationId) => Task.CompletedTask;
        public Task SendAgencyReservationNotificationAsync(string email, string agency, string room, DateTime start, DateTime end, string guest, int guests, bool breakfast, int id, bool autoConfirmed = false) { Confirmed.Add(autoConfirmed); return Task.CompletedTask; }
        public Task NotifyNewReservationAsync(int id, string? lang = null, bool isUpdate = false) => Task.CompletedTask;
        public Task NotifyGroupReservationAsync(List<int> ids, string? lang = null, bool isUpdate = false) => Task.CompletedTask;
        public Task NotifyStatusChangedAsync(int id, string oldStatus, string newStatus, string? lang = null) => Task.CompletedTask;
        public Task SendCheckInRemindersAsync() => Task.CompletedTask;
        public Task NotifyICalReservationAsync(int id, string source, bool cancelled) => Task.CompletedTask;
        public Task NotifyBookingBlockedDateAsync(string code, string room, DateTime start, DateTime end, string url) => Task.CompletedTask;
    }
}
