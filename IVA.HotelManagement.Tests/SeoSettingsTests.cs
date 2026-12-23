using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Controllers.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Heritage SEO / Google Ayarları kartı: meta açıklamalar (TR/EN/AR), GA4 kimliği ve Search Console doğrulama kodu SEO ekranından
// kaydedilir ve oraya dönülür. SaaS: değerler misafir sitesinin <head>'ine girdiği için biçimleri denetlenir.
public sealed class SeoSettingsTests
{
    [Theory]
    [InlineData("", "")]
    [InlineData("  abcDEF_123-xyz  ", "abcDEF_123-xyz")]
    [InlineData("<meta name=\"google-site-verification\" content=\"Tok3n_-AB\" />", "Tok3n_-AB")]
    [InlineData("<meta name='google-site-verification' content='x\"><script>' />", null)]
    [InlineData("kod içinde boşluk", null)]
    public void Dogrulama_kodu_ayiklanir_ve_denetlenir(string input, string? expected) =>
        Assert.Equal(expected, SiteSettingsController.SiteVerificationCode(input));

    [Fact]
    public async Task Seo_ayarlari_kaydedilir_ve_seo_ekranina_donulur()
    {
        var (controller, settings) = Create();
        var result = await controller.UpdateSeoSettings("  Deniz   kenarında\n butik otel ", "Boutique hotel", "", " g-abc123xyz ",
            "<meta name=\"google-site-verification\" content=\"ABC-123\" />", "seo");

        Assert.Equal("/Admin/Seo", Assert.IsType<RedirectResult>(result).Url);
        Assert.Equal("Deniz kenarında butik otel", settings.Values["meta_description_tr"]);
        Assert.Equal("Boutique hotel", settings.Values["meta_description_en"]);
        Assert.Equal("", settings.Values["meta_description_ar"]);
        Assert.Equal("G-ABC123XYZ", settings.Values["google_analytics_id"]);
        Assert.Equal("ABC-123", settings.Values["google_site_verification"]);
        Assert.Equal("SEO / Google ayarları güncellendi.", controller.TempData["SuccessMessage"]);
    }

    [Theory]
    [InlineData("UA-1234-1", null, "Google Analytics ölçüm kimliği G-XXXXXXXXXX biçiminde olmalıdır.")]
    [InlineData("", "bad code!", "Search Console doğrulama kodu geçersiz (harf, rakam, - ve _ ; en fazla 120 karakter).")]
    public async Task Gecersiz_deger_hicbir_seyi_kaydetmez(string ga, string? verification, string error)
    {
        var (controller, settings) = Create();
        await controller.UpdateSeoSettings("Otel", null, null, ga, verification, "seo");
        Assert.Empty(settings.Values);
        Assert.Equal(error, controller.TempData["ErrorMessage"]);

        var (tooLong, _) = Create();
        await tooLong.UpdateSeoSettings(new string('a', SiteSettingsController.MetaDescriptionMaxLength + 1), null, null, null, null, "seo");
        Assert.NotNull(tooLong.TempData["ErrorMessage"]);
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
        public Dictionary<string, string?> Values { get; } = new();
        public Task<string?> GetValueAsync(string key) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task<Dictionary<string, string?>> GetAllAsync() => Task.FromResult(new Dictionary<string, string?>(Values));
        public Task SetValueAsync(string key, string? value)
        {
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
