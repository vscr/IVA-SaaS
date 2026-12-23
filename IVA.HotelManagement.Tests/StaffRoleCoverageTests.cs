extern alias WebHost;
using System.Reflection;
using System.Security.Claims;
using IVA.HotelManagement.Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Stub = IVA.HotelManagement.Tests.NotificationDeliveryTests.Stub;

namespace IVA.HotelManagement.Tests;

// Prova canlı testinde elle sınanamayanlar (03.11.2026): personelin Fiyat/Rapor/Kasa/Ayarlar erişimi ve girişsiz
// ziyaretçi yönlendirmesi. StaffAccessTests yalnız personelin girdiği üç denetleyiciye bakar; bu test bütün panele.
public sealed class StaffRoleCoverageTests
{
    private static readonly Assembly Web = typeof(WebHost::IVA.HotelManagement.Web.Infrastructure.StaffAccess).Assembly;

    private static IEnumerable<Type> AdminControllers() => Web.GetTypes()
        .Where(t => t.IsClass && !t.IsAbstract && typeof(ControllerBase).IsAssignableFrom(t)
            && t.Namespace == "IVA.HotelManagement.Web.Controllers.Admin")
        .OrderBy(t => t.Name);

    private static IEnumerable<MethodInfo> Actions(Type controller) => controller
        .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
        .Where(m => !m.IsSpecialName && m.GetCustomAttribute<NonActionAttribute>() == null);

    private static bool Anonymous(MethodInfo action) =>
        action.GetCustomAttribute<AllowAnonymousAttribute>() != null || action.DeclaringType!.GetCustomAttribute<AllowAnonymousAttribute>() != null;

    [Fact]
    public async Task StaffReachesOnlyFrontDeskActionsAnywhereInThePanel()
    {
        // Personel ekranı ve ödeme anahtarı filtreyle değil eylem içindeki otel sahibi kontrolüyle kapanır (aşağıda).
        var allowed = (await EvaluateAsync(Staff()))
            .Where(r => r.Verdict == null && !r.Action.StartsWith("Personnel.") && r.Action != "SiteSettings.UpdatePaymentProvider")
            .Select(r => r.Action).Order().ToArray();
        Assert.Equal(new[]
        {
            "AdminRoot.Index", // /Admin kökü: yalnız Dashboard'a yönlendirir, veri göstermez
            "Calendar.GetMonthData", "Calendar.Index",
            "Calendar.ReservationSheet", // 26.11.2026: takvim gün bilgi penceresi; yalnız okur, tutarlar dashboard.finance ile
            "Calendar.UpdateDailyStatus",
            "Dashboard.Index",
            "ExchangeRate.Rates", // [AllowAnonymous]: misafir sitesinin kur JSON'u, veri yazmaz
            "PwaLink.Open",
            "ReservationManagement.Detail", "ReservationManagement.Index",
            // B1 Bugün işlem paneli. TodayCollect filtreden geçer ama eylem içinde reservations.edit ister:
            // personel 403 alır (TodayQuickActionsHttpTests).
            "ReservationManagement.TodayActions", "ReservationManagement.TodayCollect", "ReservationManagement.TodayStatus",
            "ReservationManagement.UpdateStatus"
        }, allowed);
    }

    // Personel ekranı filtreyle değil her eylemin başındaki otel sahibi kontrolüyle kapanır (Staff → 404;
    // davranışı PersonnelControllerPolicyTests sınar). Yeni eylem bu satırsız eklenirse burada yakalanır.
    [Fact]
    public void PersonnelActionsAreClosedToEveryoneButTheHotelOwner()
    {
        var source = File.ReadAllText(Path.Combine(ProvaLiveTestFindingsTests.RepositoryRoot(),
            "IVA.HotelManagement.Web", "Controllers", "Admin", "PersonnelController.cs"));
        var actions = Actions(typeof(WebHost::IVA.HotelManagement.Web.Controllers.Admin.PersonnelController)).Count();
        Assert.Equal(5, actions); // Index, Add, SetRole, SetActive, Delete (16.11.2026)
        Assert.Equal(actions, System.Text.RegularExpressions.Regex.Matches(source,
            @"public async Task<IActionResult> \w+\([^)]*\)\s*\{\s*if \(!IsHotelOwner\) return NotFound\(\);").Count);
    }

    [Fact]
    public async Task StaffCannotChangeThePaymentKeys()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Stub.For<ITenantContext>(m => m.Name switch
        {
            "get_IsResolved" => true,
            "get_Role" => (IVA.HotelManagement.Core.Entities.TenantRole?)IVA.HotelManagement.Core.Entities.TenantRole.Staff,
            _ => new TenantIdentity(Guid.NewGuid(), "synthetic", "Synthetic")
        }));
        var controller = new WebHost::IVA.HotelManagement.Web.Controllers.Admin.SiteSettingsController(null!, null!, null!, null!, null!)
        {
            ControllerContext = new() { HttpContext = new DefaultHttpContext { User = Staff(), RequestServices = services.BuildServiceProvider() } }
        };
        // 16.11.2026: panelde anahtar formu yok; anahtar isteği herkese (personel dahil) 403'tür.
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(await controller.UpdatePaymentProvider("key", "secret", "sandbox", true, false, "password", null, "odeme")).StatusCode);
    }

    [Theory]
    [InlineData("RoomManagement", "Pricing")]     // Fiyat
    [InlineData("RatePlan", "Index")]             // Fiyat planları
    [InlineData("Prices", "Index")]               // Fiyatlar (23.11.2026)
    [InlineData("Prices", "Nightly")]
    [InlineData("Prices", "Season")]
    [InlineData("Report", "Index")]               // Rapor
    [InlineData("Cash", "Index")]                 // Kasa
    [InlineData("SiteSettings", "Index")]         // Ayarlar
    [InlineData("SiteSettings", "UpdateChildPolicy")]
    public async Task StaffIsTurnedAwayFromPriceReportCashAndSettings(string controller, string action)
    {
        var verdicts = (await EvaluateAsync(Staff())).Where(r => r.Action == $"{controller}.{action}").ToList();
        Assert.NotEmpty(verdicts);
        Assert.All(verdicts, v => Assert.True(v.Verdict is "AccessDenied" or "Forbid", $"{v.Action}: {v.Verdict ?? "izinli"}"));
    }

    // Girişsiz ziyaretçi: [AllowAnonymous] dışındaki her panel eylemi bir [Authorize] taşır, yani kimlik doğrulama
    // ara katmanı onu /Admin/Login'e yönlendirir (ServiceCollectionExtensions LoginPath).
    [Fact]
    public void EveryPanelActionChallengesAnonymousVisitors()
    {
        var open = AdminControllers().SelectMany(c => Actions(c).Select(a => (c, a)))
            .Where(x => !Anonymous(x.a)
                && !x.c.GetCustomAttributes<AuthorizeAttribute>(true).Concat(x.a.GetCustomAttributes<AuthorizeAttribute>(true)).Any())
            .Select(x => $"{x.c.Name}.{x.a.Name}").ToList();
        Assert.Empty(open);
        var anonymous = AdminControllers().SelectMany(c => Actions(c).Where(Anonymous).Select(a => $"{c.Name}.{a.Name}")).ToList();
        Assert.Equal(new[] { "ExchangeRateController.Rates" }, anonymous);

        var auth = File.ReadAllText(Path.Combine(ProvaLiveTestFindingsTests.RepositoryRoot(), "IVA.HotelManagement.Web", "Extensions", "ServiceCollectionExtensions.cs"));
        Assert.Contains("options.LoginPath = IVA.HotelManagement.Web.Infrastructure.PanelAuthPaths.Login;", auth);
        Assert.Contains("options.AccessDeniedPath = IVA.HotelManagement.Web.Infrastructure.PanelAuthPaths.AccessDenied;", auth);
    }

    // Rol kapısı artı sınıf/eylem yetki filtreleri, MVC'nin çalıştırdığı sırayla.
    private static async Task<List<(string Action, string? Verdict)>> EvaluateAsync(ClaimsPrincipal user)
    {
        var services = new ServiceCollection()
            .AddSingleton(Stub.For<IPermissionService>(_ => Task.FromResult(false)))
            .AddSingleton(Stub.For<IModuleService>(_ => Task.FromResult(true)))
            .BuildServiceProvider();
        var results = new List<(string, string?)>();
        foreach (var type in AdminControllers())
            foreach (var method in Actions(type))
            {
                var name = $"{type.Name.Replace("Controller", "")}.{method.Name}";
                var attributes = type.GetCustomAttributes(true).Concat(method.GetCustomAttributes(true)).ToList();
                if (!Anonymous(method))
                {
                    var roles = attributes.OfType<AuthorizeAttribute>().Where(a => a.Roles != null)
                        .All(a => a.Roles!.Split(',').Any(r => user.IsInRole(r.Trim())));
                    if (!roles) { results.Add((name, "Forbid")); continue; }
                }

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

    private static ClaimsPrincipal Staff() =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.Role, "Staff"), new Claim(ClaimTypes.Name, "personel")], "Test"));
}
