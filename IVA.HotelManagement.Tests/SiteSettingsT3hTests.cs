using System.Text.Json;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Controllers.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Heritage T3h (Site Ayarları): Konaklama Koşulları kartı (evcil hayvan/sigara dahil), çocuk politikası kartındaki azami
// çocuk sayısı (SaaS eki), Ödeme sekmesinin sayfa yenilenmeden kaydı (JSON) ve şirket yasal bilgileri.
public sealed class SiteSettingsT3hTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_about_image_replacement_keeps_the_previous_asset(bool failSettingWrite)
    {
        var settings = new Settings();
        settings.Values["about_image"] = "/uploads/tenants/synthetic/site/old.png";
        settings.FailWrite = failSettingWrite;
        var files = new FailingReplacementFiles(!failSettingWrite);
        var controller = new SiteSettingsController(settings, files, null!, null!, null!);
        using var bytes = new MemoryStream([1, 2, 3]);
        var photo = new FormFile(bytes, 0, bytes.Length, "photo", "new.png");
        await Assert.ThrowsAsync<IOException>(() => controller.UploadAboutImage(photo, null));
        Assert.Equal("/uploads/tenants/synthetic/site/old.png", settings.Values["about_image"]);
        Assert.False(files.PreviousAssetDeleted);
    }

    private sealed class FailingReplacementFiles(bool failUpload) : IFileUploadService
    {
        public bool PreviousAssetDeleted { get; private set; }
        public bool IsValidImage(string fileName, long fileSize) => true;
        public bool IsValidVideo(string fileName, long fileSize) => false;
        public bool DeleteImage(string filePath) { PreviousAssetDeleted = true; return true; }
        public Task<(string FileName, string FilePath, long FileSize)> UploadImageAsync(Stream fileStream, string originalFileName, string subFolder) =>
            failUpload ? Task.FromException<(string, string, long)>(new IOException("Synthetic upload failure"))
                : Task.FromResult(("new.png", "/uploads/tenants/synthetic/site/new.png", 3L));
    }

    [Fact]
    public async Task Stay_policy_saves_times_and_pet_and_smoking_rules()
    {
        var (controller, settings) = Create();

        var result = await controller.UpdateStayPolicy("14:30", "10:00", "allowed", "not_allowed", "genel");

        Assert.Equal("/Admin/Branding", Assert.IsType<RedirectResult>(result).Url);
        Assert.Equal("14:30", settings.Values[StayPolicy.CheckInTimeKey]);
        Assert.Equal("10:00", settings.Values[StayPolicy.CheckOutTimeKey]);
        var policy = StayPolicy.FromSettings(settings.Values);
        Assert.True(policy.PetsAllowed);
        Assert.False(policy.SmokingAllowed);

        // "Belirtilmemiş" kuralı temizler (misafire gösterilmez).
        await controller.UpdateStayPolicy("14:30", "10:00", "", null, "genel");
        Assert.Null(StayPolicy.FromSettings(settings.Values).PetsAllowed);
        Assert.Null(StayPolicy.FromSettings(settings.Values).SmokingAllowed);
    }

    [Theory]
    [InlineData("25:00", "11:00", null)]
    [InlineData("15:00", "11:00", "maybe")]
    public async Task Invalid_stay_policy_changes_nothing(string checkIn, string checkOut, string? pets)
    {
        var (controller, settings) = Create();

        await controller.UpdateStayPolicy(checkIn, checkOut, pets, null, "genel");

        Assert.Empty(settings.Values);
        Assert.NotNull(controller.TempData["ErrorMessage"]);
    }

    [Fact]
    public async Task Child_policy_card_saves_clamped_maximum_child_count_only_when_sent()
    {
        var (controller, settings) = Create();

        await controller.UpdateChildPolicy(["6"], ["free"], [""], "genel", maximumChildCount: 12);
        Assert.Equal("8", settings.Values["maximum_child_count"]);
        Assert.True(settings.Values.ContainsKey(ChildPolicy.BandsKey));

        settings.Values["maximum_child_count"] = "3";
        await controller.UpdateChildPolicy(["6"], ["free"], [""], "genel");
        Assert.Equal("3", settings.Values["maximum_child_count"]);
    }

    [Fact]
    public async Task Payment_forms_answer_json_to_fetch_and_redirect_otherwise()
    {
        var (controller, settings) = Create();
        settings.Values["payment_online_enabled"] = "true";
        controller.Request.Headers.XRequestedWith = "XMLHttpRequest";

        var json = Assert.IsType<JsonResult>(await controller.UpdateBankTransfer(true, " Ziraat ", "tr33 0006 1005 1978 6457 8413 26", "Otel A", "odeme"));
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(json.Value));
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("success", doc.RootElement.GetProperty("level").GetString());
        // Paket yetkisi var, sağlayıcı hazırlığı bildirilmedi: panel "açık" demez.
        Assert.True(doc.RootElement.GetProperty("payment").GetProperty("granted").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("payment").GetProperty("onlineEnabled").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("payment").GetProperty("bankOffered").GetBoolean());
        Assert.Equal("Ziraat", settings.Values["payment_bank_name"]);
        Assert.Equal("TR33 0006 1005 1978 6457 8413 26", settings.Values["payment_bank_iban"]);
        Assert.Null(controller.TempData["SuccessMessage"]);

        var timeouts = Assert.IsType<JsonResult>(await controller.UpdatePaymentTimeouts(0, 3, 4, "odeme"));
        Assert.NotNull(timeouts.Value);
        Assert.Equal("1", settings.Values["reservation_timeout_creditcard_minutes"]);

        var (plain, _) = Create();
        var back = Assert.IsType<RedirectResult>(await plain.UpdatePaymentTimeouts(30, 2, 6, "odeme"));
        Assert.NotNull(plain.TempData["SuccessMessage"]);
        Assert.Equal("/Admin/PaymentMethods", back.Url);
    }

    [Fact]
    public async Task Legal_info_feeds_footer_and_draft_keys()
    {
        var (controller, settings) = Create();

        var back = await controller.UpdateLegalInfo(" Örnek Turizm Ltd. Şti. ", "0123456789012345", "otel@hs01.kep.tr", null, "yasal");

        Assert.Equal("Örnek Turizm Ltd. Şti.", settings.Values[SiteBranding.CompanyTitleKey]);
        Assert.Equal("0123456789012345", settings.Values["legal_mersis"]);
        Assert.Equal("otel@hs01.kep.tr", settings.Values["legal_kep"]);
        Assert.Equal("", settings.Values["legal_trade_registry"]);
        Assert.Equal("/Admin/CompanyTax", Assert.IsType<RedirectResult>(back).Url);
    }

    private static (SiteSettingsController Controller, Settings Settings) Create()
    {
        var settings = new Settings();
        var http = new DefaultHttpContext();
        var controller = new SiteSettingsController(settings, null!, null!, null!, null!)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new NoTempData())
        };
        return (controller, settings);
    }

    private sealed class Settings : ISiteSettingService
    {
        public bool FailWrite { get; set; }
        public Dictionary<string, string?> Values { get; } = new();
        public Task<string?> GetValueAsync(string key) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task<Dictionary<string, string?>> GetAllAsync() => Task.FromResult(new Dictionary<string, string?>(Values));
        public Task SetValueAsync(string key, string? value)
        {
            if (FailWrite) throw new IOException("Synthetic settings failure");
            Values[key] = value;
            return Task.CompletedTask;
        }
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
