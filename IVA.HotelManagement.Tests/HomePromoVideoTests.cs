using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Controllers.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class HomePromoVideoTests
{
    private const string Id = "THf3Kpp9xG4";
    private const string Url = "https://www.youtube.com/watch?v=" + Id;

    [Theory]
    [InlineData(Url)]
    [InlineData(" https://youtu.be/THf3Kpp9xG4?si=ignored ")]
    [InlineData("https://m.youtube.com/watch?v=THf3Kpp9xG4&t=10")]
    [InlineData("https://www.youtube-nocookie.com/embed/THf3Kpp9xG4?autoplay=0")]
    [InlineData("https://youtube.com/shorts/THf3Kpp9xG4")]
    [InlineData("https://youtube.com/live/THf3Kpp9xG4")]
    public void Known_youtube_urls_are_rebuilt_from_only_the_video_id(string input)
    {
        Assert.True(HomePromoVideo.TryParseUrl(input, out var id));
        Assert.Equal(Id, id);
        var video = new HomePromoVideo(true, id);
        Assert.True(video.IsVisible);
        Assert.Equal(Url, video.WatchUrl);
        Assert.StartsWith("https://www.youtube-nocookie.com/embed/" + Id + "?", video.EmbedUrl);
        Assert.Contains("playlist=" + Id, video.EmbedUrl);
        Assert.DoesNotContain("ignored", video.EmbedUrl);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("http://www.youtube.com/watch?v=THf3Kpp9xG4")]
    [InlineData("https://www.youtube.com.evil.example/watch?v=THf3Kpp9xG4")]
    [InlineData("https://www.youtube.com@evil.example/watch?v=THf3Kpp9xG4")]
    [InlineData("https://user@youtube.com/watch?v=THf3Kpp9xG4")]
    [InlineData("https://youtube.com:444/watch?v=THf3Kpp9xG4")]
    [InlineData("https://youtube.com/watch?v=THf3Kpp9xG4&v=aaaaaaaaaaa")]
    [InlineData("https://youtube.com/embed/THf3Kpp9xG4/extra")]
    [InlineData("https://youtu.be/too-short")]
    [InlineData("https://youtube.com/channel/THf3Kpp9xG4")]
    [InlineData("<iframe src=\"https://youtube.com/embed/THf3Kpp9xG4\"></iframe>")]
    [InlineData("https://youtube.com/watch?v=THf3Kpp9xG4%22")]
    public void Arbitrary_addresses_markup_and_ambiguous_ids_are_rejected(string input)
    {
        Assert.False(HomePromoVideo.TryParseUrl(input, out var id));
        Assert.Null(id);
    }

    [Fact]
    public void Missing_disabled_and_corrupt_settings_hide_the_section()
    {
        var settings = new Dictionary<string, string?>();
        Assert.False(HomePromoVideo.FromSettings(settings).IsVisible);
        foreach (var raw in new[] { "bad-json", "null", "{\"Enabled\":true,\"VideoId\":\"<script>\"}",
                     new HomePromoVideo(false, Id).Serialize(), new HomePromoVideo(true, Id + "\n").Serialize() })
        {
            settings[HomePromoVideo.SettingKey] = raw;
            Assert.False(HomePromoVideo.FromSettings(settings).IsVisible);
        }
    }

    [Fact]
    public void Embed_matches_reference_parameters_and_reads_the_previous_setting_format()
    {
        var settings = new Dictionary<string, string?>
        {
            [HomePromoVideo.SettingKey] = "{\"Enabled\":true,\"VideoId\":\"THf3Kpp9xG4\",\"PosterPath\":\"/uploads/old.jpg\"}"
        };
        var video = HomePromoVideo.FromSettings(settings);
        Assert.True(video.IsVisible);
        Assert.Equal("https://www.youtube-nocookie.com/embed/THf3Kpp9xG4?controls=0&autoplay=1&mute=1&loop=1&playlist=THf3Kpp9xG4&rel=0", video.EmbedUrl);
        Assert.Equal("{\"Enabled\":true,\"VideoId\":\"THf3Kpp9xG4\"}", video.Serialize());
    }

    [Fact]
    public async Task Save_uses_one_setting_and_disable_preserves_the_video()
    {
        var (controller, settings) = Create();
        var result = Assert.IsType<RedirectResult>(await controller.UpdateHomeVideo(true, Url));
        Assert.Equal("/Admin/Branding", result.Url);
        Assert.Equal(new HomePromoVideo(true, Id), HomePromoVideo.FromSettings(settings.Values));
        Assert.Equal(1, settings.Writes);
        await controller.UpdateHomeVideo(false, Url);
        Assert.False(HomePromoVideo.FromSettings(settings.Values).IsVisible);
        Assert.Equal(Id, HomePromoVideo.FromSettings(settings.Values).VideoId);
        Assert.Equal("unchanged", settings.Values["other"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://evil.example/video")]
    public async Task Invalid_or_missing_enabled_url_keeps_previous_configuration(string? url)
    {
        var (controller, settings) = Create();
        var previous = settings.Values[HomePromoVideo.SettingKey];
        await controller.UpdateHomeVideo(true, url);
        Assert.Equal(previous, settings.Values[HomePromoVideo.SettingKey]);
        Assert.Equal(0, settings.Writes);
        Assert.NotNull(controller.TempData["ErrorMessage"]);
    }

    [Fact]
    public async Task Invalid_model_binding_cannot_silently_disable_the_video()
    {
        var (controller, settings) = Create();
        controller.ModelState.AddModelError("enabled", "invalid boolean");
        await controller.UpdateHomeVideo(false, Url);
        Assert.Equal(0, settings.Writes);
    }

    [Fact]
    public async Task Failed_save_preserves_the_previous_configuration()
    {
        var (controller, settings) = Create();
        var previous = settings.Values[HomePromoVideo.SettingKey];
        settings.FailWrite = true;
        await Assert.ThrowsAsync<IOException>(() => controller.UpdateHomeVideo(false, Url));
        Assert.Equal(previous, settings.Values[HomePromoVideo.SettingKey]);
    }

    private static (SiteSettingsController Controller, Settings Settings) Create()
    {
        var settings = new Settings();
        settings.Values[HomePromoVideo.SettingKey] = new HomePromoVideo(true, Id).Serialize();
        settings.Values["other"] = "unchanged";
        var http = new DefaultHttpContext();
        return (new SiteSettingsController(settings, null!, null!, null!, null!)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new NoTempData())
        }, settings);
    }

    private sealed class Settings : ISiteSettingService
    {
        public Dictionary<string, string?> Values { get; } = new();
        public int Writes { get; private set; }
        public bool FailWrite { get; set; }
        public Task<string?> GetValueAsync(string key) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task<Dictionary<string, string?>> GetAllAsync() => Task.FromResult(new Dictionary<string, string?>(Values));
        public Task SetValueAsync(string key, string? value)
        {
            if (FailWrite) throw new IOException("Synthetic failure");
            Values[key] = value;
            Writes++;
            return Task.CompletedTask;
        }
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
