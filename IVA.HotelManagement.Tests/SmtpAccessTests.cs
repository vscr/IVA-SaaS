using System.Security.Claims;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Web.Controllers.Admin;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class SmtpAccessTests
{
    [Theory]
    [InlineData("Admin", true, true)]
    [InlineData("Manager", true, false)]
    [InlineData("Staff", true, false)]
    [InlineData("Agency", true, false)]
    [InlineData("CustomProfile", true, false)]
    [InlineData("Admin", false, false)]
    public void SettingsEditAndProfileClaimsNeverGrantSmtp(string role, bool authenticated, bool allowed)
    {
        var user = User(role, authenticated);
        var context = new AuthorizationFilterContext(new ActionContext(new DefaultHttpContext { User = user },
            new(), new ActionDescriptor(), new ModelStateDictionary()), []);
        new SmtpAdministratorAttribute().OnAuthorization(context);
        Assert.Equal(allowed, context.Result == null);
        if (!allowed) Assert.Equal(403, Assert.IsType<StatusCodeResult>(context.Result).StatusCode);
    }

    [Theory]
    [InlineData("Admin", true)]
    [InlineData("Manager", false)]
    public async Task SettingsPageNeverReceivesPasswordAndOtherProfilesNeverReadMailConfiguration(string role, bool allowed)
    {
        var settings = new FakeSettings();
        var mailCalls = 0;
        var rooms = NotificationDeliveryTests.Stub.For<IRoomService>(_ => Task.FromResult<IEnumerable<RoomListDto>>([]));
        var mail = NotificationDeliveryTests.Stub.For<IMailConfigurationService>(_ =>
        { mailCalls++; return Task.FromResult(new SmtpSettings { Host = "synthetic.smtp.test", Password = "Synthetic-SMTP-secret" }); });
        var controller = new SiteSettingsController(settings, null!, rooms, mail, null!)
        { ControllerContext = new() { HttpContext = new DefaultHttpContext { User = User(role, true) } } };
        var result = Assert.IsType<ViewResult>(await controller.Index());
        var model = Assert.IsType<Dictionary<string, string?>>(result.Model);
        Assert.Equal("intact", model["site_name"]);
        Assert.DoesNotContain(model.Keys, k => k.StartsWith("smtp_"));
        Assert.Equal(allowed ? 1 : 0, mailCalls);
        if (allowed)
        {
            Assert.True((bool)controller.ViewBag.HasMailPassword);
            Assert.Empty(((SmtpSettings)controller.ViewBag.MailSettings).Password);
        }
        else Assert.Null(controller.ViewBag.MailSettings);
    }

    private static ClaimsPrincipal User(string role, bool authenticated) => new(new ClaimsIdentity(
        [new(ClaimTypes.Role, role), new("permission", "settings.edit"), new("permission", "settings.view")], authenticated ? "test" : null));

    private sealed class FakeSettings : ISiteSettingService
    {
        public Task<Dictionary<string, string?>> GetAllAsync() => Task.FromResult(new Dictionary<string, string?>
        { ["smtp_password_protected"] = "Synthetic-ciphertext", ["smtp_username"] = "synthetic-user", ["site_name"] = "intact" });
        public Task<string?> GetValueAsync(string key) => throw new NotSupportedException();
        public Task SetValueAsync(string key, string? value) => throw new NotSupportedException();
    }
}
