using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Controllers.Admin;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Xunit;
using Stub = IVA.HotelManagement.Tests.NotificationDeliveryTests.Stub;

namespace IVA.HotelManagement.Tests;

// C7: tenant Staff (front desk) never gets the Admin role; it may only run actions marked [StaffAllowed] within a
// fixed permission set, and may only check guests in/out. Enforced server-side by the real filter attributes.
public sealed class StaffAccessTests
{
    private static readonly Type[] StaffControllers = [typeof(DashboardController), typeof(CalendarController), typeof(ReservationManagementController)];

    // ---------- AT-C7-1 ----------
    [Fact]
    public async Task StaffReachesOnlyTheFrontDeskActions()
    {
        var allowed = new List<string>();
        var denied = new List<string>();
        foreach (var (name, verdict) in await EvaluateAsync(Principal("Staff")))
            (verdict == null ? allowed : denied).Add(name);

        Assert.Equal(new[]
        {
            // 26.11.2026: takvimin gün bilgi penceresi (reservations.view; tutar ve Hızlı Düzenle ön büroya gösterilmez).
            "Calendar.GetMonthData", "Calendar.Index", "Calendar.ReservationSheet", "Calendar.UpdateDailyStatus",
            "Dashboard.Index",
            "ReservationManagement.Detail", "ReservationManagement.Index",
            // B1: TodayCollect personelde eylem içinde 403 döner (TodayQuickActionsHttpTests).
            "ReservationManagement.TodayActions", "ReservationManagement.TodayCollect", "ReservationManagement.TodayStatus",
            "ReservationManagement.UpdateStatus"
        }, allowed.Distinct().Order());
        Assert.NotEmpty(denied);
        // Every refusal goes to /Admin/AccessDenied (or the role gate), never renders data.
        foreach (var (name, verdict) in await EvaluateAsync(Principal("Staff")))
            if (verdict != null) Assert.True(verdict is "AccessDenied" or "Forbid", $"{name}: {verdict}");
        // Spot checks from the screen plan (S2).
        foreach (var action in new[] { "ReservationManagement.Create", "ReservationManagement.Edit", "ReservationManagement.Export", "ReservationManagement.Approvals" })
            Assert.Contains(action, denied);
    }

    [Fact]
    public async Task AdminIsNotRestrictedByTheStaffFilters()
    {
        var results = await EvaluateAsync(Principal("Admin"));
        Assert.All(results, r => Assert.True(r.Verdict == null, $"{r.Action}: {r.Verdict}"));
    }

    [Fact]
    public async Task StaffWithAnAdminRoleClaimIsNotStaffOnly()
    {
        // Tenant mode projects one role; a principal that is also Admin is treated as Admin, not narrowed.
        Assert.False(StaffAccess.IsStaffOnly(Principal("Staff", "Admin")));
        Assert.True(StaffAccess.IsStaffOnly(Principal("Staff")));
        Assert.False(StaffAccess.IsStaffOnly(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "Staff")])))); // unauthenticated
        Assert.Equal(new[] { "calendar.view", "dashboard.view", "reservations.status", "reservations.view" }, StaffAccess.Permissions.Order());
        await Task.CompletedTask;
    }

    // ---------- AT-C7-2 ----------
    [Theory]
    [InlineData(ReservationStatus.Confirmed, false)]
    [InlineData(ReservationStatus.Cancelled, false)]
    [InlineData(ReservationStatus.Pending, false)]
    [InlineData(ReservationStatus.CheckedIn, true)]
    [InlineData(ReservationStatus.CheckedOut, true)]
    public async Task StaffUpdateStatusIsLimitedToCheckInAndOut(ReservationStatus status, bool accepted)
    {
        var reservations = new Reservations();
        var controller = Management(reservations, Principal("Staff"));

        var json = Json(await controller.UpdateStatus(7, status));

        Assert.Equal(accepted, json.GetProperty("success").GetBoolean());
        if (accepted) Assert.Equal(1, reservations.StatusUpdates);
        else
        {
            Assert.Equal("Bu durum değişikliği için yetkiniz yok; personel yalnız giriş/çıkış yapabilir.", json.GetProperty("message").GetString());
            Assert.Equal(0, reservations.StatusUpdates);
        }
    }

    [Fact]
    public async Task AdminMayStillApproveAndCancel()
    {
        var reservations = new Reservations();
        foreach (var status in new[] { ReservationStatus.Confirmed, ReservationStatus.Cancelled })
            Assert.True(Json(await Management(reservations, Principal("Admin")).UpdateStatus(7, status)).GetProperty("success").GetBoolean());
        Assert.Equal(2, reservations.StatusUpdates);
    }

    [Theory]
    [InlineData(ReservationStatus.Cancelled, 1, false)]
    [InlineData(ReservationStatus.Confirmed, 1, false)]
    [InlineData(ReservationStatus.CheckedIn, 0, true)]
    public async Task StaffDailyStatusIsLimitedToCheckInAndOut(ReservationStatus status, int dayOffset, bool accepted)
    {
        var reservations = new Reservations();
        var controller = Calendar(reservations, Principal("Staff"));

        var json = Json(await controller.UpdateDailyStatus(7, (int)status, DateTime.Today.AddDays(dayOffset).ToString("yyyy-MM-dd")));

        Assert.Equal(accepted, json.GetProperty("success").GetBoolean());
        if (!accepted)
        {
            Assert.Equal("Bu işlem için yetkiniz yok; personel yalnız giriş/çıkış yapabilir.", json.GetProperty("message").GetString());
            Assert.Equal(0, reservations.StatusUpdates);
        }
    }

    [Fact]
    public async Task AdminMayStillCancelFromTheCalendar()
    {
        var reservations = new Reservations();
        var json = Json(await Calendar(reservations, Principal("Admin")).UpdateDailyStatus(7, (int)ReservationStatus.Cancelled, DateTime.Today.AddDays(1).ToString("yyyy-MM-dd")));
        Assert.True(json.GetProperty("success").GetBoolean(), json.ToString());
        Assert.Equal(1, reservations.StatusUpdates);
    }

    // Takvimin günlük durum listesi de misafir durum e-postasını tetikler; rezervasyon detayındaki UpdateStatus ile aynı
    // çağrı (eski/yeni durum). Gönderim koşulları (e-posta açık, misafir e-postası, iptal bildirimi ayarı) serviste.
    [Theory]
    [InlineData(ReservationStatus.Cancelled, 1)]
    [InlineData(ReservationStatus.CheckedIn, 0)]
    [InlineData(ReservationStatus.CheckedOut, -1)]
    public async Task CalendarDailyStatusNotifiesTheGuestLikeTheDetailPage(ReservationStatus status, int dayOffset)
    {
        var viaCalendar = new NotificationRecorder();
        var calendar = Calendar(new Reservations(), Principal("Admin"));
        calendar.HttpContext.RequestServices = new ServiceCollection().AddSingleton(viaCalendar.Service).BuildServiceProvider();
        var json = Json(await calendar.UpdateDailyStatus(7, (int)status, DateTime.Today.AddDays(dayOffset).ToString("yyyy-MM-dd")));
        Assert.True(json.GetProperty("success").GetBoolean(), json.ToString());

        var viaDetail = new NotificationRecorder();
        var management = Management(new Reservations(), Principal("Admin"), viaDetail.Service);
        Assert.True(Json(await management.UpdateStatus(7, status)).GetProperty("success").GetBoolean());

        Assert.Equal([(7, "Confirmed", status.ToString())], viaCalendar.Calls);
        Assert.Equal(viaDetail.Calls, viaCalendar.Calls);
    }

    [Fact]
    public async Task CalendarCancelSucceedsWhenTheGuestNotificationFails()
    {
        var reservations = new Reservations();
        var calendar = Calendar(reservations, Principal("Admin"));
        calendar.HttpContext.RequestServices = new ServiceCollection()
            .AddSingleton(Stub.For<IReservationNotificationService>(_ => throw new InvalidOperationException("smtp down")))
            .BuildServiceProvider();
        var json = Json(await calendar.UpdateDailyStatus(7, (int)ReservationStatus.Cancelled, DateTime.Today.AddDays(1).ToString("yyyy-MM-dd")));
        Assert.True(json.GetProperty("success").GetBoolean(), json.ToString());
        Assert.Equal(1, reservations.StatusUpdates);
    }

    // ---------- helpers ----------

    private sealed class NotificationRecorder
    {
        public List<(int Id, string Old, string New)> Calls { get; } = [];
        public IReservationNotificationService Service { get; }
        public NotificationRecorder() => Service = ArgsStub.For<IReservationNotificationService>((method, args) =>
        {
            if (method.Name != nameof(IReservationNotificationService.NotifyStatusChangedAsync))
                throw new InvalidOperationException("Unexpected notification: " + method.Name);
            Calls.Add(((int)args[0]!, (string)args[1]!, (string)args[2]!));
            return Task.CompletedTask;
        });
    }

    public class ArgsStub : DispatchProxy
    {
        public Func<MethodInfo, object?[], object?> Handler = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!, args ?? []);
        public static T For<T>(Func<MethodInfo, object?[], object?> handler) where T : class
        {
            var proxy = Create<T, ArgsStub>();
            ((ArgsStub)(object)proxy).Handler = handler;
            return proxy;
        }
    }

    // Runs the role gate plus every authorization filter attribute (class and action) the way MVC would.
    private static async Task<List<(string Action, string? Verdict)>> EvaluateAsync(ClaimsPrincipal user)
    {
        var services = new ServiceCollection()
            .AddSingleton(Stub.For<IPermissionService>(_ => Task.FromResult(false)))
            .AddSingleton(Stub.For<IModuleService>(_ => Task.FromResult(true))) // modules on: only roles/permissions decide
            .BuildServiceProvider();
        var results = new List<(string, string?)>();
        foreach (var type in StaffControllers)
            foreach (var method in type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                         .Where(m => !m.IsSpecialName && m.GetCustomAttribute<NonActionAttribute>() == null))
            {
                var name = $"{type.Name.Replace("Controller", "")}.{method.Name}";
                var attributes = type.GetCustomAttributes(true).Concat(method.GetCustomAttributes(true)).ToList();
                var roles = attributes.OfType<AuthorizeAttribute>().Where(a => a.Roles != null)
                    .All(a => a.Roles!.Split(',').Any(r => user.IsInRole(r.Trim())));
                if (!roles) { results.Add((name, "Forbid")); continue; }

                var http = new DefaultHttpContext { User = user, RequestServices = services };
                var action = new ActionContext(http, new RouteData(), new ActionDescriptor { EndpointMetadata = attributes });
                var context = new AuthorizationFilterContext(action, attributes.OfType<IFilterMetadata>().ToList());
                foreach (var filter in attributes.OfType<IFilterMetadata>())
                {
                    if (filter is IAsyncAuthorizationFilter asyncFilter) await asyncFilter.OnAuthorizationAsync(context);
                    else if (filter is IAuthorizationFilter syncFilter) syncFilter.OnAuthorization(context);
                    if (context.Result != null) break;
                }
                results.Add((name, context.Result switch
                {
                    null => null,
                    RedirectToActionResult r => r.ActionName,
                    // Panel refusals go to /Admin/AccessDenied, anonymous visitors to /Admin/Login.
                    RedirectResult { Url: "/Admin/AccessDenied" } => "AccessDenied",
                    RedirectResult { Url: "/Admin/Login" } => "Login",
                    var other => other.GetType().Name
                }));
            }
        return results;
    }

    private static ClaimsPrincipal Principal(params string[] roles) =>
        new(new ClaimsIdentity(roles.Select(r => new Claim(ClaimTypes.Role, r)).Append(new Claim(ClaimTypes.Name, "user")), "Test"));

    private static JsonElement Json(IActionResult result) => JsonSerializer.SerializeToElement(Assert.IsType<JsonResult>(result).Value);

    private static T Prepare<T>(T controller, ClaimsPrincipal user) where T : Controller
    {
        var http = new DefaultHttpContext { User = user };
        http.Request.Headers["X-Requested-With"] = "XMLHttpRequest";
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        controller.TempData = new TempDataDictionary(http, Stub.For<ITempDataProvider>(_ => new Dictionary<string, object>()));
        return controller;
    }

    private static ReservationManagementController Management(Reservations reservations, ClaimsPrincipal user,
        IReservationNotificationService? notifications = null) => Prepare(new ReservationManagementController(
        reservations.Service,
        Stub.For<IRoomService>(m => throw new InvalidOperationException(m.Name)),
        Stub.For<IRoomPricingService>(m => throw new InvalidOperationException(m.Name)),
        notifications ?? Stub.For<IReservationNotificationService>(_ => Task.CompletedTask),
        Stub.For<ISiteSettingService>(m => throw new InvalidOperationException(m.Name)),
        Stub.For<IReservationExcelExportService>(m => throw new InvalidOperationException(m.Name)),
        Stub.For<IPaymentManagementService>(m => throw new InvalidOperationException(m.Name)),
        Stub.For<IPermissionService>(_ => Task.FromResult(false))), user);

    private static CalendarController Calendar(Reservations reservations, ClaimsPrincipal user) => Prepare(new CalendarController(
        Stub.For<ICalendarService>(m => throw new InvalidOperationException(m.Name)),
        Stub.For<IBlockedDateService>(m => throw new InvalidOperationException(m.Name)),
        Stub.For<ISiteSettingService>(m => throw new InvalidOperationException(m.Name)),
        Stub.For<IRoomService>(m => throw new InvalidOperationException(m.Name)),
        reservations.Service,
        Stub.For<IPermissionService>(_ => Task.FromResult(false)),
        null!), user);

    private sealed class Reservations
    {
        public int StatusUpdates;
        public IReservationService Service { get; }
        public Reservations() => Service = Stub.For<IReservationService>(method => method.Name switch
        {
            nameof(IReservationService.GetForEditAsync) => Task.FromResult<ReservationEditDto?>(new ReservationEditDto
            {
                Id = 7, RoomId = 1, CheckInDate = DateTime.Today.AddDays(-1), CheckOutDate = DateTime.Today.AddDays(3),
                Status = ReservationStatus.Confirmed, Source = ReservationSources.Direct, GuestName = "Misafir", GuestCount = 2
            }),
            nameof(IReservationService.UpdateStatusAsync) => Updated(),
            _ => throw new InvalidOperationException("Unexpected reservation call: " + method.Name)
        });
        private Task<(bool, string?)> Updated() { StatusUpdates++; return Task.FromResult<(bool, string?)>((true, null)); }
    }
}
