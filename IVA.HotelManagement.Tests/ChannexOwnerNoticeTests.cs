using IVA.HotelManagement.Web.Controllers.Admin;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 22.11.2026: Kanal Yönetimi (/admin/ChannelManager) sahibe teknik metin göstermez. Sahip yüzeyi denetleyicinin kendi
// filtresinden (OnActionExecutionAsync) geçer; platform desteği yöntemleri doğrudan çağırır ve teknik metni görür.
public sealed class ChannexOwnerNoticeTests
{
    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private static ChannexController Bare()
    {
        var http = new DefaultHttpContext();
        return new ChannexController(null!, null!, null!, null!, null!, null!)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new NoTempData())
        };
    }

    internal static async Task RunOwnerFilterAsync(Controller controller, string action)
    {
        var descriptor = new ControllerActionDescriptor { RouteValues = new Dictionary<string, string?> { ["action"] = action } };
        var context = new ActionContext(controller.HttpContext, new RouteData(), descriptor);
        var executing = new ActionExecutingContext(context, new List<IFilterMetadata>(), new Dictionary<string, object?>(), controller);
        await controller.OnActionExecutionAsync(executing,
            () => Task.FromResult(new ActionExecutedContext(context, new List<IFilterMetadata>(), controller)));
    }

    [Theory]
    [InlineData("Channex HTTP 401: API anahtarını platformdan yenileyin.")]
    [InlineData("Başka bir Channex işlemi çalışıyor. Kısa süre sonra tekrar deneyin.")]
    [InlineData("Channex işlemi tamamlanamadı. Yapılandırma, migration ve API erişimini kontrol edin.")]
    public async Task OwnerScreenReplacesAnyTechnicalErrorWithThePlainSentence(string technical)
    {
        var controller = Bare();
        controller.TempData["ChannexError"] = technical;
        await RunOwnerFilterAsync(controller, nameof(ChannexController.Index));
        Assert.Equal(ChannexController.OwnerFailedMessage, controller.TempData["ChannexError"]);
    }

    [Theory]
    [InlineData(ChannelProblemNotice.Busy)]
    [InlineData(ChannelProblemNotice.SetupPending)]
    [InlineData(ChannexController.OwnerFailedMessage)]
    public async Task OwnerScreenKeepsPlainSentencesSoBusyIsNotHidden(string plain)
    {
        var controller = Bare();
        controller.TempData["ChannexError"] = plain;
        await RunOwnerFilterAsync(controller, nameof(ChannexController.Index));
        Assert.Equal(plain, controller.TempData["ChannexError"]);
    }

    [Fact]
    public void OwnerSentencesCarryNoTechnicalWords()
    {
        foreach (var text in new[] { ChannexController.OwnerFailedMessage, ChannexController.OwnerTimeoutMessage })
            foreach (var word in new[] { "Channex", "HTTP", "API", "migration", "kuyruk", "zaman aşımı", "ACK" })
                Assert.DoesNotContain(word, text, StringComparison.OrdinalIgnoreCase);
    }
}
