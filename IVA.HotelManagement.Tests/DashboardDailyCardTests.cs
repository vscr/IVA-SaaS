extern alias WebHost;

using System.Security.Claims;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;
using DashboardController = WebHost::IVA.HotelManagement.Web.Controllers.Admin.DashboardController;
using WhatsAppLink = WebHost::IVA.HotelManagement.Web.Helpers.WhatsAppLink;

namespace IVA.HotelManagement.Tests;

// 16.11.2026 günlük durum kartı: takvimdeki "Günlük Konaklama Durumu" işlemleri Bugün sayfasına taşındı.
// İzinler takvimdekiyle aynı: giriş/çıkış ve WhatsApp calendar.view ile, "Tahsilat al" ön büro dışındakilere.
public sealed class DashboardDailyCardTests
{
    [Theory]
    [InlineData("Admin", true, true, true)]
    [InlineData("Staff", false, true, false)]
    [InlineData("Manager", true, true, true)]
    [InlineData("Manager", false, false, false)]
    public async Task Daily_actions_follow_the_calendar_permission(string role, bool calendarView, bool status, bool collect)
    {
        var controller = new DashboardController(new EmptyDashboard(),
            new Permissions(key => key == "dashboard.view" || (key is "calendar.view" or "reservations.edit" && calendarView)))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, role), new Claim(ClaimTypes.Name, "u") }, "Test"))
                }
            }
        };

        Assert.IsType<ViewResult>(await controller.Index());
        Assert.Equal(status, (bool)controller.ViewBag.CanDailyStatus);
        Assert.Equal(collect, (bool)controller.ViewBag.CanDailyCollect);
    }

    [Fact]
    public async Task Calendar_permission_alone_does_not_offer_collection()
    {
        var controller = new DashboardController(new EmptyDashboard(),
            new Permissions(key => key is "dashboard.view" or "calendar.view"))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, "Manager") }, "Test")) } }
        };
        Assert.IsType<ViewResult>(await controller.Index());
        Assert.False((bool)controller.ViewBag.CanDailyCollect);
    }

    [Theory]
    [InlineData("0532 123 45 67", "905321234567")]
    [InlineData("+90 (555) 000-11-22", "905550001122")]
    [InlineData("0049 151 2345678", "491512345678")]
    [InlineData("12345", "")]
    [InlineData(null, "")]
    public void WhatsApp_number_matches_the_reservation_detail_rule(string? phone, string expected)
    {
        Assert.Equal(expected, WhatsAppLink.Number(phone));
        Assert.Equal(expected.Length == 0 ? null : "https://wa.me/" + expected, WhatsAppLink.Url(phone));
    }

    [Fact]
    public void Calendar_has_no_daily_section_and_dashboard_has_no_reports_tab()
    {
        var web = Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web");
        string Read(params string[] parts) => File.ReadAllText(Path.Combine(new[] { web }.Concat(parts).ToArray()));

        var calendarView = Read("Views", "Admin", "Calendar", "Index.cshtml");
        var calendarJs = Read("wwwroot", "js", "pages", "admin-calendar.js");
        var calendarController = Read("Controllers", "Admin", "CalendarController.cs");
        foreach (var gone in new[] { "todayPanel", "todayContent", "loadTodayStatus", "changeTodayDate" })
        {
            Assert.DoesNotContain(gone, calendarView);
            Assert.DoesNotContain(gone, calendarJs);
        }
        Assert.DoesNotContain("TodayStatus(", calendarController);
        Assert.Contains("UpdateDailyStatus(", calendarController);   // kartın uç noktası kalır

        var dashboard = Read("Views", "Admin", "Dashboard", "Index.cshtml");
        Assert.DoesNotContain("\"reports\"", dashboard);
        Assert.DoesNotContain("\"/Admin/Report\"", dashboard);
        Assert.Contains("admin-dashboard-daily.js", dashboard);
        Assert.Contains("id=\"dashDaily\"", dashboard);
    }

    private sealed class EmptyDashboard : IDashboardService
    {
        public Task<DashboardDto> GetDashboardDataAsync(DateTime? date = null) => Task.FromResult(new DashboardDto { Date = DateTime.Today });
    }

    private sealed class Permissions(Func<string, bool> can) : IPermissionService
    {
        public Task<bool> HasPermissionAsync(string roleName, string permissionKey) => Task.FromResult(can(permissionKey));
        public Task<List<Permission>> GetAllPermissionsAsync() => throw new NotSupportedException();
        public Task<List<RolePermission>> GetRolePermissionsAsync(string roleName) => throw new NotSupportedException();
        public Task SetPermissionAsync(string roleName, string permissionKey, bool isGranted) => throw new NotSupportedException();
        public Task ResetRolePermissionsToDefaultsAsync(string roleName) => throw new NotSupportedException();
        public Task SeedPermissionsAsync() => throw new NotSupportedException();
    }
}
