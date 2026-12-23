using IVA.HotelManagement.Core.Helpers;
using Xunit;

namespace IVA.HotelManagement.Tests;

public class HeroSlidesTests
{
    [Fact]
    public void UsesLegacyImageUntilSlidesAreConfigured()
    {
        var settings = new Dictionary<string, string?>
        {
            [HeroSlides.LegacyKey] = "/uploads/tenants/a/site/old.jpg",
            [HeroSlides.SettingKey] = "not-json"
        };

        Assert.Equal(["/uploads/tenants/a/site/old.jpg"], HeroSlides.FromSettings(settings));
        settings[HeroSlides.SettingKey] = "[\"/new.jpg\",\"/new.jpg\",\"/second.jpg\"]";
        Assert.Equal(["/new.jpg", "/second.jpg"], HeroSlides.FromSettings(settings));
    }

    [Fact]
    public void ReorderingOnlyMovesAnExistingSlideOnePlace()
    {
        var slides = new[] { "/one.jpg", "/two.jpg", "/three.jpg" };
        Assert.Equal(["/two.jpg", "/one.jpg", "/three.jpg"], HeroSlides.Move(slides, "/two.jpg", -1));
        Assert.Equal(slides, HeroSlides.Move(slides, "/missing.jpg", -1));
        Assert.Equal(slides, HeroSlides.Move(slides, "/one.jpg", -1));
    }
}
