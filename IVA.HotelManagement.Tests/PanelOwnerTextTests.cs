extern alias WebHost;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Xunit;
using ChannelProblemNotice = WebHost::IVA.HotelManagement.Web.Infrastructure.ChannelProblemNotice;
using RoomFeatureAssignmentController = WebHost::IVA.HotelManagement.Web.Controllers.Admin.RoomFeatureAssignmentController;

namespace IVA.HotelManagement.Tests;

// 22.11.2026 — Paket C: otel sahibi paneli "aşırı basit ama hatasız". Sahip belirsiz başarı mesajı ("Güncellendi."),
// ham JSON ya da teknik kanal metni ("Başka bir Channex işlemi…", "API anahtarı ve Property ID") görmez. Mesajlar toast
// olarak kalır.
public sealed class PanelOwnerTextTests
{
    private static string Web => Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web");
    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([Web, .. parts]));
    private static string Controller(string name) => Read("Controllers", "Admin", name + ".cs");

    [Fact]
    public void SuccessToastsSayWhatWasDone()
    {
        var catalog = Controller("FeatureCatalogController");
        Assert.DoesNotContain("\"Güncellendi.\"", catalog);
        Assert.Contains("özelliği güncellendi.", catalog);

        var assignment = Controller("RoomFeatureAssignmentController");
        Assert.DoesNotContain("\"Eklendi.\"", assignment);
        Assert.DoesNotContain("\"Kaldırıldı.\"", assignment);
        Assert.Contains("\"Özellik odaya eklendi.\"", assignment);
        Assert.Contains("\"Özellik odadan kaldırıldı.\"", assignment);
        Assert.Contains("\"Özellik adedi güncellendi.\"", assignment);

        Assert.DoesNotContain("\"Fiyat güncellendi.\"", Controller("ExtraServiceController"));
        Assert.Contains("\"Ek hizmetin bu odadaki fiyatı güncellendi.\"", Controller("ExtraServiceController"));
        Assert.DoesNotContain("\"Fiyat güncellendi.\"", Controller("RoomManagementController"));
        Assert.Contains("\"Sezon fiyatı güncellendi.\"", Controller("RoomManagementController"));
        Assert.DoesNotContain("\"Görseller güncellendi.\"", Controller("PageManagementController"));
        Assert.Contains("\"Görsel açıklamaları ve sırası kaydedildi.\"", Controller("PageManagementController"));

        var platform = Read("Controllers", "PlatformController.cs");
        Assert.DoesNotContain("\"Paket güncellendi.\"", platform);
        Assert.Contains("\"Otelin paketi ve modülleri güncellendi.\"", platform);

        var calendar = Read("wwwroot", "js", "pages", "admin-calendar.js");
        Assert.DoesNotContain("'İşlem tamamlandı.'", calendar);
        Assert.Contains("'Seçili günler satışa kapatıldı.'", calendar);
        Assert.Contains("'Seçili günler satışa açıldı.'", calendar);
    }

    [Theory]
    [InlineData("CalendarController")]
    [InlineData("ExtraServiceController")]
    [InlineData("RoomFeatureAssignmentController")]
    [InlineData("RoomManagementController")]
    [InlineData("RoomTypeController")]
    public void OwnerControllersNeverShowTheRawChannelExceptionText(string name)
    {
        var source = Controller(name);
        Assert.Contains("this.ChannelProblem(ex)", source);
        // catch (ChannexStagingException ex) ... ex.Message: teknik metin sahibe ulaşmasın.
        var raw = Regex.Matches(source, @"catch \(ChannexStagingException ex\)[^;]*?;", RegexOptions.Singleline)
            .Where(m => m.Value.Contains("ex.Message", StringComparison.Ordinal)).Select(m => m.Value).ToList();
        Assert.Empty(raw);
        var blocks = Regex.Matches(source, @"catch \(ChannexStagingException ex\)\s*\{(?<body>[^{}]*)\}", RegexOptions.Singleline);
        Assert.NotEmpty(blocks);
        Assert.All(blocks, b => Assert.DoesNotContain("ex.Message", b.Groups["body"].Value));
    }

    [Fact]
    public void ChannelExceptionBecomesOnePlainSentence()
    {
        var busy = new ChannexStagingException("Başka bir Channex işlemi çalışıyor. Kısa süre sonra tekrar deneyin.",
            code: ChannexStagingException.LockBusyCode);
        var other = new ChannexStagingException("Oda 1: oda tipi Channex ile eşleştirilmemiş. Önce içerik senkronizasyonu yapın.");
        Assert.Equal(ChannelProblemNotice.Busy, ChannelProblemNotice.ForOwner(busy));
        Assert.Equal(ChannelProblemNotice.Rejected, ChannelProblemNotice.ForOwner(other));
        foreach (var text in new[] { ChannelProblemNotice.Busy, ChannelProblemNotice.Rejected, ChannelProblemNotice.SetupPending })
        {
            Assert.DoesNotContain("Channex", text);
            Assert.DoesNotContain("senkronizasyon", text);
        }
        Assert.Contains("değişiklik kaydedilmedi", ChannelProblemNotice.Busy);
        Assert.Contains("tekrar deneyin", ChannelProblemNotice.Busy);
    }

    [Fact]
    public async Task FeatureFormsReturnToThePageWithAToast_NotRawJson()
    {
        var busy = new ChannexStagingException("Başka bir Channex işlemi çalışıyor. Kısa süre sonra tekrar deneyin.",
            code: ChannexStagingException.LockBusyCode);
        var assignment = NotificationDeliveryTests.Stub.For<IRoomFeatureAssignmentService>(method =>
            method.ReturnType == typeof(Task<int>) ? Task.FromException<int>(busy) : Task.FromException(busy));
        var rooms = NotificationDeliveryTests.Stub.For<IRoomService>(_ => null);
        RoomFeatureAssignmentController Make() => new(assignment, rooms)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
            TempData = new TempDataDictionary(new DefaultHttpContext(),
                NotificationDeliveryTests.Stub.For<ITempDataProvider>(_ => new Dictionary<string, object>()))
        };

        foreach (var (controller, result) in new (RoomFeatureAssignmentController, Func<RoomFeatureAssignmentController, Task<IActionResult>>)[]
                 {
                     (Make(), c => c.Assign(7, 3)), (Make(), c => c.Unassign(11, 7)), (Make(), c => c.UpdateQuantity(11, 7, 2))
                 })
        {
            var redirect = Assert.IsType<RedirectToActionResult>(await result(controller));
            Assert.Equal("Manage", redirect.ActionName);
            Assert.Equal(7, redirect.RouteValues!["roomId"]);
            Assert.Equal(ChannelProblemNotice.Busy, controller.TempData["ErrorMessage"]);
            Assert.False(controller.TempData.ContainsKey("Success"));
        }

        // Sürükle-bırak sıralaması AJAX'tır: 409 kalır, gövdede yalnız sade cümle.
        var reorder = Assert.IsType<ConflictObjectResult>(await Make().Reorder([1, 2]));
        Assert.Equal(ChannelProblemNotice.Busy, reorder.Value!.GetType().GetProperty("error")!.GetValue(reorder.Value));
    }

    [Fact]
    public void ChannelSourcePageShowsOneSentenceNotTheSetupChecklist()
    {
        var view = Read("Views", "Admin", "ChannelSource", "Index.cshtml");
        Assert.DoesNotContain("Model.Channex.Missing)", view);
        Assert.DoesNotContain("Platform yöneticisi kurulumu tamamlayınca seçilebilir", view);
        Assert.Contains("ChannelProblemNotice.SetupPending", view);
        Assert.DoesNotContain("Channel manager", view);
        Assert.DoesNotContain("Channex oda eşleştirme ve izleme", view);
        Assert.Contains("</i>Kanal Yönetimi</a>", view);
        Assert.Contains("\"Kanal yöneticisi\"", view);
        Assert.Equal("Rezervasyon kanalı bağlantısı henüz tamamlanmadı; destek ekibimiz kuruyor.", ChannelProblemNotice.SetupPending);
        // Teknik liste platformun Channex kurulum ekranında kalır.
        Assert.Contains("status.Missing", Read("Views", "Platform", "ChannexSetup.cshtml"));
    }

    [Fact]
    public void PageAddressLabelIsPlain()
    {
        var view = Read("Views", "Admin", "PageManagement", "Edit.cshtml");
        Assert.DoesNotContain("Adres (slug)", view);
        Assert.Contains(">Sayfa adresi</label>", view);
    }
}
