extern alias WebHost;

using System.Net;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    private const string SyntheticChannexKey = "synthetic-channex-key";
    private const string SyntheticProperty = "11111111-1111-4111-8111-111111111111";

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PlatformEntersTheConnectionAndTheHotelChoosesOneChannelSource()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "source-a");
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(a.Id, "Synthetic", [ModuleKeys.IcalSync]);
            await scope.ServiceProvider.GetRequiredService<WebHost::IVA.HotelManagement.Web.Services.ChannexActivationService>().GrantAsync(a.Id);
        }

        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        var detail = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, $"/Platform/{a.Id}"));
        Assert.Contains($"/Platform/{a.Id}/Channex", detail);
        Assert.DoesNotContain("OTA import", detail);
        Assert.DoesNotContain("ImportAuthority", detail);
        Assert.DoesNotContain("AuthorityLabel", detail);

        var setup =$"/Platform/{a.Id}/Channex";
        var form = new Dictionary<string, string> { ["Environment"] = "Staging", ["ApiKey"] = SyntheticChannexKey, ["PropertyId"] = SyntheticProperty, ["HorizonDays"] = "120" };
        using (var noCsrf = await platform.PostAsync($"{setup}/Connection", new FormUrlEncodedContent(form)))
            Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        var unknown = new Dictionary<string, string>(form) { ["Environment"] = "Elsewhere" };
        using (var refused = await IsolatedSaasHost.PostAsync(platform, setup, $"{setup}/Connection", unknown))
            Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        Assert.Contains("yalnız Staging veya Production", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, setup)));
        using (var saved = await IsolatedSaasHost.PostAsync(platform, setup, $"{setup}/Connection", form))
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        var savedPage = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, setup));
        Assert.Contains("Kayıtlı. Değiştirmek için girin", savedPage);
        Assert.Contains(SyntheticProperty, savedPage);
        Assert.Contains("value=\"120\"", savedPage);
        Assert.DoesNotContain(SyntheticChannexKey, savedPage);

        using var owner = host.Client(a.Host);
        await IsolatedSaasHost.LoginAsync(owner, a.Email);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(setup)).StatusCode);
        var integrations = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/Integrations"));
        Assert.DoesNotContain("<span>Ek hizmetler</span>", integrations);
        Assert.DoesNotContain("<span>PDF onay belgesi</span>", integrations);
        Assert.DoesNotContain("Channex kanal yöneticisi", integrations);
        Assert.Contains("<span>Kanal yöneticisi</span>", integrations);

        const string channelManager = "/admin/ChannelManager";
        using (var legacy = await owner.GetAsync("/Admin/Channex"))
        {
            Assert.Equal(HttpStatusCode.MovedPermanently, legacy.StatusCode);
            Assert.Equal(channelManager, legacy.Headers.Location?.OriginalString);
        }

        var channexPage = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, channelManager));
        Assert.Contains("</i>Kanal Yönetimi</h1>", channexPage);
        Assert.DoesNotContain($"href=\"{channelManager}/RoomTypes\"", channexPage);
        Assert.DoesNotContain($"action=\"{channelManager}/ContentSync\"", channexPage);
        MenuActive(MenuNavigation(channexPage), channelManager, "Channels");
        Assert.Equal(HttpStatusCode.Redirect, (await owner.GetAsync($"{channelManager}/RoomTypes")).StatusCode);
        Assert.DoesNotContain($"{channelManager}/Connect", channexPage);
        Assert.Contains("/Admin/ChannelSource", channexPage);
        using (var contentSync = await IsolatedSaasHost.PostAsync(owner, channelManager, $"{channelManager}/ContentSync", new()))
        {
            Assert.Equal(HttpStatusCode.NotFound, contentSync.StatusCode);
        }
        var token = IsolatedSaasHost.Input(channexPage, "__RequestVerificationToken");
        using (var gone = await owner.PostAsync($"{channelManager}/Connect", new FormUrlEncodedContent(new Dictionary<string, string>(form) { ["__RequestVerificationToken"] = token })))
            Assert.Contains(gone.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });

        const string source = "/Admin/ChannelSource";
        var sourcePage = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, source));
        Assert.Contains("Kanal Kaynağı", sourcePage);
        Assert.Contains("Kanal yöneticisi", sourcePage);
        Assert.DoesNotContain("Channel manager", sourcePage);
        Assert.DoesNotContain("Channex oda eşleştirme", sourcePage);
        Assert.DoesNotContain("Tarayıcı", sourcePage);
        using (var noCsrf = await owner.PostAsync(source, new FormUrlEncodedContent(new Dictionary<string, string> { ["source"] = "Ical" })))
            Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        using (var invalid = await IsolatedSaasHost.PostAsync(owner, source, source, new() { ["source"] = "Tarayici" }))
            Assert.Equal(HttpStatusCode.Redirect, invalid.StatusCode);
        Assert.Contains("Geçerli bir kanal kaynağı", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, source)));
        using (var ical = await IsolatedSaasHost.PostAsync(owner, source, source, new() { ["source"] = "Ical" }))
            Assert.Equal(HttpStatusCode.Redirect, ical.StatusCode);
        Assert.Equal("true", await IcalSettingAsync(host, a));
        var icalPage = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/Calendar/IcalSettings"));
        Assert.DoesNotContain("UpdateIcalSyncEnabled", icalPage);
        Assert.Contains("icalRoomsForm", icalPage);

        // The acceptance host has no route to Channex, so setup fails: iCal must keep running.
        using (var channex = await IsolatedSaasHost.PostAsync(owner, source, source, new() { ["source"] = "Channex" }))
            Assert.Equal(HttpStatusCode.Redirect, channex.StatusCode);
        Assert.Equal("true", await IcalSettingAsync(host, a));
        Assert.Contains("Şu an seçili", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, source)));

        // Plan #7: ham bağlantı hatası (HTTP 401) otel sahibine gösterilmez, sade metin görünür; platform teknik metni görür.
        const string rawError = "Channex HTTP 401 (unauthorized). API erişimini ve gönderilen alanları kontrol edin.";
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.Tenants.SingleAsync(t => t.Id == a.Id)).ChannexWebhookLastError = rawError;
            await db.SaveChangesAsync();
        }
        var problemPage = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, source));
        Assert.Contains(WebHost::IVA.HotelManagement.Web.Infrastructure.ChannelProblemNotice.Owner, problemPage);
        Assert.DoesNotContain("HTTP 401", problemPage);
        Assert.DoesNotContain("Teknik ayrıntı", problemPage);
        var managerPage = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, channelManager));
        Assert.DoesNotContain("HTTP 401", managerPage);
        Assert.Contains("Bağlantıda sorun var.", managerPage);
        Assert.Contains(rawError, WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, $"/Platform/{a.Id}")));

        var b = await HotelAsync(host, "source-b");
        using var other = host.Client(b.Host);
        await IsolatedSaasHost.LoginAsync(other, b.Email);
        // iCal is in every package, so the page opens; the first hotel's choice must not reach this one.
        Assert.Equal(HttpStatusCode.OK, (await other.GetAsync(source)).StatusCode);
        Assert.NotEqual("true", await IcalSettingAsync(host, b));
    }

    private static async Task<string?> IcalSettingAsync(IsolatedSaasHost host, Hotel hotel)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializePlatformAsync(hotel.Id);
        return await scope.ServiceProvider.GetRequiredService<ISiteSettingService>().GetValueAsync(ChannelSourceGuard.IcalSettingKey);
    }
}
