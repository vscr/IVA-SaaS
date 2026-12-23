extern alias WebHost;

using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Xunit;
using OperationsModel = WebHost::IVA.HotelManagement.Web.Models.ChannexOperationsViewModel;

namespace IVA.HotelManagement.Tests;

public sealed class ChannexReadbackViewTests
{
    [Theory]
    [InlineData(ChannelSyncOperation.Availability, ChannelSyncStatus.Completed, null, true)]
    [InlineData(ChannelSyncOperation.RatesAndRestrictions, ChannelSyncStatus.Completed, null, true)]
    [InlineData(ChannelSyncOperation.FullSync, ChannelSyncStatus.Completed, "ari_change", false)]
    [InlineData(ChannelSyncOperation.Availability, ChannelSyncStatus.Pending, null, false)]
    public async Task RealQueueViewWarnsOnlyForCompletedRemoteAriWithoutTaskEvidence(ChannelSyncOperation operation,
        ChannelSyncStatus status, string? aggregateType, bool warning)
    {
        var job = new ChannelSyncOutbox { Operation = operation, Status = status, AggregateType = aggregateType };
        var html = System.Net.WebUtility.HtmlDecode(await RenderAsync("_SyncJobEvidence", job));
        Assert.Equal(warning, html.Contains("Görev kimliği kaydı yok; sertifikasyon kanıtı olarak kullanmayın.", StringComparison.Ordinal));
        Assert.DoesNotContain("Channex görev kimliği", html);
    }

    [Fact]
    public async Task QueueViewDisplaysRealTaskUuidAndEncodesErrors()
    {
        var task = Guid.NewGuid().ToString("D");
        var job = new ChannelSyncOutbox { Operation = ChannelSyncOperation.Availability, Status = ChannelSyncStatus.Completed,
            PayloadJson = JsonSerializer.Serialize(new ChannexAriBatch("availability", [], [task])) };
        var html = await RenderAsync("_SyncJobEvidence", job);
        Assert.Contains(task, html);
        Assert.DoesNotContain("sertifikasyon", System.Net.WebUtility.HtmlDecode(html));
        job.LastError = "<script>alert('unsafe')</script>";
        html = await RenderAsync("_SyncJobEvidence", job);
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.DoesNotContain(task, html);
    }

    [Fact]
    public async Task DetailedViewShowsMissingOccupancyValuesAndEncodesLocalLabels()
    {
        var date = new DateOnly(2026, 11, 10);
        var report = new ChannexReadbackDetails(DateTime.UtcNow, ChannexEnvironment.Staging, Guid.NewGuid().ToString(),
            [new(date, "room-id", "<script>unsafe</script>", "plan-id", "Kişi fiyatı", 3,
                "6.300,00 TL", null, ChannexReadbackCellStatus.Missing, "Bu kişi fiyatı yanıtta yok.")], 1, 0, 0, 1);
        var html = await RenderAsync("_ReadbackDetails", new OperationsModel { ReadbackDetails = report });
        var text = System.Net.WebUtility.HtmlDecode(html);
        Assert.Contains("10.11.2026", text);
        Assert.Contains("3 kişi", text);
        Assert.Contains("6.300,00 TL", text);
        Assert.Contains("Yanıtta yok", text);
        Assert.Contains("room-id", text);
        Assert.Contains("plan-id", text);
        Assert.Contains("takvimin tamamının doğrulandığı anlamına gelmez", text);
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;", html);
    }

    [Fact]
    public async Task DetailLimitAndUnavailableResultsAreExplicitInRealView()
    {
        var report = new ChannexReadbackDetails(DateTime.UtcNow, ChannexEnvironment.Staging, Guid.NewGuid().ToString(), [], 501, 501, 0, 0);
        var model = new OperationsModel { ReadbackDetails = report };
        var html = System.Net.WebUtility.HtmlDecode(await RenderAsync("_ReadbackDetails", model));
        Assert.Contains("501 alan ayrıntı sınırı nedeniyle listelenmedi", html);
        model.ReadbackDetails = null;
        model.State = new ChannexSyncState { LastReadbackAt = DateTime.UtcNow };
        html = System.Net.WebUtility.HtmlDecode(await RenderAsync("_ReadbackDetails", model));
        Assert.Contains("yeniden çalıştırın", html);
        Assert.DoesNotContain("data-readback-details", html);
    }

    // Platform Kanal desteği "Doğrulama" bölümü: full_primary yeşil rozet ve kısa bilgi notu taşır; kısmi sarı kalır.
    [Theory]
    [InlineData("full_primary", "badge ok", "Tam doğrulandı (ana kişi fiyatı)", true)]
    [InlineData("full", "badge ok", "Tam doğrulandı", false)]
    [InlineData("partial", "badge warn", "Kısmi doğrulandı", false)]
    public async Task SupportScreenShowsPrimaryOnlyReadbackAsGreenWithNote(string status, string badgeClass, string text, bool note)
    {
        var model = new OperationsModel
        {
            Configured = true, PlatformActive = true, PropertyId = Guid.NewGuid().ToString("D"),
            State = new ChannexSyncState { LastReadbackStatus = status, LastReadbackAt = DateTime.UtcNow, LastFeedPollAt = DateTime.UtcNow }
        };
        var html = System.Net.WebUtility.HtmlDecode(await RenderViewAsync("/Views/Platform/_ChannelSupportOperations.cshtml", model,
            services => services.AddSingleton(new WebHost::IVA.HotelManagement.Web.Platform.ReleaseIdentity(null))));
        Assert.Contains($"<span class=\"{badgeClass}\">{text}</span>", html);
        Assert.Equal(note, html.Contains("diğer kişi fiyatları gönderildi ama API'den okunamıyor", StringComparison.Ordinal));
        Assert.Equal(status != "partial", html.Contains("Kanallarınız güncel.", StringComparison.Ordinal));
        Assert.DoesNotContain("style=", html);
    }

    // Compiled production Razor, isolated MVC services only: no listening socket, database or external API.
    internal static Task<string> RenderAsync(string partial, object model) =>
        RenderViewAsync($"/Views/Admin/Channex/{partial}.cshtml", model);

    internal static async Task<string> RenderViewAsync(string viewPath, object model, Action<IServiceCollection>? services = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(WebHost::IVA.HotelManagement.Web.Controllers.Admin.ChannexController).Assembly.GetName().Name,
            ContentRootPath = Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web"),
            EnvironmentName = "Development"
        });
        builder.Services.AddControllersWithViews();
        services?.Invoke(builder.Services);
        await using var app = builder.Build();
        await using var scope = app.Services.CreateAsyncScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        var action = new ActionContext(http, new RouteData(), new ActionDescriptor());
        var engine = scope.ServiceProvider.GetRequiredService<IRazorViewEngine>();
        var result = engine.GetView(null, viewPath, false);
        Assert.True(result.Success, string.Join(", ", result.SearchedLocations ?? []));
        var data = new ViewDataDictionary(new EmptyModelMetadataProvider(), new ModelStateDictionary()) { Model = model };
        var tempData = new TempDataDictionary(http, scope.ServiceProvider.GetRequiredService<ITempDataProvider>());
        using var writer = new StringWriter();
        await result.View.RenderAsync(new ViewContext(action, result.View, data, tempData, writer, new HtmlHelperOptions()));
        return writer.ToString();
    }
}
