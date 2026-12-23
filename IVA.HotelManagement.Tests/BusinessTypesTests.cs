using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Controllers.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Xunit;

namespace IVA.HotelManagement.Tests;

// BULGU-1 (Ceviz, 05.11.2026): sihirbaz ve Site Ayarları aynı işletme türü listesini kullanır; seçim korunur ve misafir
// sitesinin yapısal verisine doğru türle yansır. Eski kayıtlı değerlerin hiçbiri değişmez.
public sealed class BusinessTypesTests
{
    [Fact]
    public void Catalog_has_ten_unique_types_with_boutique_hotel_and_no_motel()
    {
        Assert.Equal(10, BusinessTypes.All.Count);
        Assert.Equal(BusinessTypes.All.Count, BusinessTypes.All.Select(o => o.Value.ToLowerInvariant()).Distinct().Count());
        Assert.Equal("Hotel", BusinessTypes.Find(BusinessTypes.BoutiqueHotel)!.SchemaType);
        Assert.Null(BusinessTypes.Find("Motel"));
        Assert.Equal(BusinessTypes.Default, BusinessTypes.All[0].Value);
    }

    [Theory]
    // Bugün kayıtlı olabilecek bütün değerler (sihirbaz: Hotel/Villa/Bungalow/Apart; ayarlar: Hotel/LodgingBusiness/Resort).
    [InlineData("Hotel", "Hotel")]
    [InlineData("Villa", "LodgingBusiness")]
    [InlineData("Bungalow", "LodgingBusiness")]
    [InlineData("Apart", "LodgingBusiness")]
    [InlineData("LodgingBusiness", "LodgingBusiness")]
    [InlineData("Resort", "Resort")]
    [InlineData("Pension", "BedAndBreakfast")]
    [InlineData("Hostel", "Hostel")]
    [InlineData("Camping", "Campground")]
    public void Every_stored_value_is_in_the_catalog_with_its_schema_type(string stored, string schemaType)
    {
        var option = BusinessTypes.Find(stored);
        Assert.NotNull(option);
        Assert.Equal(stored, option!.Value);
        Assert.Equal(schemaType, BusinessTypes.SchemaTypeFor(stored, "Hotel"));
    }

    [Fact]
    public void Schema_type_follows_business_type_and_falls_back_for_unknown_values()
    {
        // Ayarlarda "Tatil Tesisi" seçilmiş ama schema anahtarı seed'deki Hotel'de kalmış otel: artık Resort.
        Assert.Equal("Resort", BusinessTypes.SchemaTypeFor("Resort", "Hotel"));
        Assert.Equal("LodgingBusiness", BusinessTypes.SchemaTypeFor(" bungalow ", null));
        // Listede olmayan eski değer: kayıtlı schema türü korunur; geçersiz ya da boşsa Hotel.
        Assert.Equal("Motel", BusinessTypes.SchemaTypeFor("Motel", "Motel"));
        Assert.Equal("Hotel", BusinessTypes.SchemaTypeFor("Motel", "<script>"));
        Assert.Equal("Hotel", BusinessTypes.SchemaTypeFor(null, null));
    }

    [Fact]
    public void Normalize_returns_canonical_value_keeps_unchanged_legacy_value_and_rejects_others()
    {
        Assert.Equal("Bungalow", BusinessTypes.Normalize("bungalow", "Hotel"));
        Assert.Equal(BusinessTypes.Default, BusinessTypes.Normalize("  ", "Villa"));
        Assert.Equal("Motel", BusinessTypes.Normalize("Motel", "Motel"));
        Assert.Null(BusinessTypes.Normalize("Motel", "Hotel"));
        Assert.Null(BusinessTypes.Normalize("Motel", null));
    }

    [Theory]
    [InlineData("Bungalow", "LodgingBusiness")]
    [InlineData("Resort", "Resort")]
    [InlineData("BoutiqueHotel", "Hotel")]
    public async Task Site_settings_keeps_the_selected_type_and_updates_structured_data(string submitted, string schemaType)
    {
        var (controller, settings) = Create();
        settings.Values[BusinessTypes.SettingKey] = "Hotel";
        settings.Values[BusinessTypes.SchemaSettingKey] = "Hotel";

        await Save(controller, submitted);

        Assert.Equal(submitted, settings.Values[BusinessTypes.SettingKey]);
        Assert.Equal(schemaType, settings.Values[BusinessTypes.SchemaSettingKey]);
        Assert.NotNull(controller.TempData["SuccessMessage"]);
    }

    [Fact]
    public async Task Site_settings_preserves_an_unknown_legacy_value_and_its_schema_type()
    {
        var (controller, settings) = Create();
        settings.Values[BusinessTypes.SettingKey] = "Motel";
        settings.Values[BusinessTypes.SchemaSettingKey] = "LodgingBusiness";

        await Save(controller, "Motel");

        Assert.Equal("Motel", settings.Values[BusinessTypes.SettingKey]);
        Assert.Equal("LodgingBusiness", settings.Values[BusinessTypes.SchemaSettingKey]);
    }

    [Fact]
    public async Task Site_settings_rejects_a_type_outside_the_catalog_without_writing()
    {
        var (controller, settings) = Create();
        settings.Values[BusinessTypes.SettingKey] = "Bungalow";

        await Save(controller, "Castle");

        Assert.Equal("Bungalow", settings.Values[BusinessTypes.SettingKey]);
        Assert.False(settings.Values.ContainsKey("site_name"));
        Assert.Equal("Geçersiz işletme tipi.", controller.TempData["ErrorMessage"]);
    }

    private static Task<IActionResult> Save(SiteSettingsController controller, string businessType) =>
        controller.UpdateBusinessIdentity("Ceviz", "Ceviz Bungalow", businessType, null, null, null, null, null, null, "genel");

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
