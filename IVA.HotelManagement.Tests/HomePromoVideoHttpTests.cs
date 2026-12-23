using System.Net;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class HomePromoVideoHttpTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Owner_can_toggle_video_without_changing_another_hotel()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        foreach (var slug in new[] { "video-on", "video-off" })
        {
            await using var scope = host.Services.CreateAsyncScope();
            var sp = scope.ServiceProvider;
            var result = await sp.GetRequiredService<TenantOnboardingService>().CreateAsync(slug, "Synthetic " + slug,
                slug + "@example.test", IsolatedSaasHost.Password, "Synthetic Owner");
            var catalog = sp.GetRequiredService<TenantCatalogService>();
            var domain = await catalog.AddDomainAsync(result.Tenant.Id, slug + ".localhost");
            await catalog.VerifyDomainAsync(result.Tenant.Id, domain.Id);
            await catalog.SetActiveAsync(result.Tenant.Id, true);
            await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(result.Tenant.Id);
            await sp.GetRequiredService<ISiteSettingService>().SetValueAsync("setup_completed", "true");
        }
        using var owner = host.Client("video-on.localhost");
        using var other = host.Client("video-off.localhost");
        Assert.DoesNotContain("data-home-video", await IsolatedSaasHost.PageAsync(owner, "/"));
        await IsolatedSaasHost.LoginAsync(owner, "video-on@example.test");
        foreach (var enabled in new[] { true, false, true })
        {
            using var result = await IsolatedSaasHost.PostAsync(owner, "/Admin/Branding", "/Admin/Branding/UpdateHomeVideo",
                new() { ["enabled"] = enabled.ToString(), ["videoUrl"] = "https://youtu.be/THf3Kpp9xG4" });
            Assert.Equal(HttpStatusCode.Redirect, result.StatusCode);
            var home = await IsolatedSaasHost.PageAsync(owner, "/");
            Assert.Equal(enabled, home.Contains("data-home-video"));
            Assert.DoesNotContain("data-home-video", await IsolatedSaasHost.PageAsync(other, "/"));
            if (enabled)
            {
                Assert.Contains("youtube-nocookie.com/embed/THf3Kpp9xG4", home);
                Assert.Contains("<iframe class=\"home-video\"", home);
                Assert.Contains("controls=0&amp;autoplay=1&amp;mute=1&amp;loop=1", home);
                Assert.DoesNotContain("data-video-play", home);
                Assert.DoesNotContain("data-video-stop", home);
                Assert.DoesNotContain("home-video.js", home);
            }
        }
        using var invalid = await IsolatedSaasHost.PostAsync(owner, "/Admin/Branding", "/Admin/Branding/UpdateHomeVideo",
            new() { ["enabled"] = "true", ["videoUrl"] = "https://evil.example/video" });
        Assert.Equal(HttpStatusCode.Redirect, invalid.StatusCode);
        Assert.Contains("data-home-video", await IsolatedSaasHost.PageAsync(owner, "/"));
        using var noToken = await owner.PostAsync("/Admin/Branding/UpdateHomeVideo",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["enabled"] = "false" }));
        Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
    }
}
