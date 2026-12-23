extern alias WebHost;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;
using Hosting = WebHost::IVA.HotelManagement.Web.Extensions.ServiceCollectionExtensions;
using Pipeline = WebHost::IVA.HotelManagement.Web.Extensions.ApplicationBuilderExtensions;
using Asset = WebHost::IVA.HotelManagement.Web.Infrastructure.PublicAssetCache;
using Limits = WebHost::IVA.HotelManagement.Web.Infrastructure.UploadLimits;
using UploadMiddleware = WebHost::IVA.HotelManagement.Web.Middleware.UploadRequestLimitMiddleware;

namespace IVA.HotelManagement.Tests;

public sealed class CloudflareHostingTests
{
    [Theory]
    [InlineData("loginByIp", 10)]
    [InlineData("passwordRecoveryByIp", 5)]
    [InlineData("passwordResetByIp", 10)]
    [InlineData("agencyLoginByIp", 10)]
    [InlineData("setupByIp", 10)]
    [InlineData("availabilityByIp", 30)]
    [InlineData("reservationCheckByIp", 60)]
    [InlineData("reservationCreateByIp", 5)]
    [InlineData("reservationLookupByIp", 10)]
    [InlineData("paymentByIp", 6)]
    [InlineData("contactByIp", 5)]
    [InlineData("channexWebhookByIp", 120)]
    public async Task NormalizedNginxClientIpsUseSeparateRateLimitBuckets(string policy, int permits)
    {
        await using var host = await Probe.Start(policy);
        for (var i = 0; i < permits; i++)
            Assert.Equal(HttpStatusCode.OK, (await host.Send("/limited", "198.51.100.10")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await host.Send("/limited", "198.51.100.10")).StatusCode);
        using var different = await host.Send("/limited", "198.51.100.11");
        Assert.Equal(HttpStatusCode.OK, different.StatusCode);
        Assert.Equal("198.51.100.11/https", await different.Content.ReadAsStringAsync());
        // Changing a raw CF header never changes the normalized partition key.
        Assert.Equal(HttpStatusCode.TooManyRequests,
            (await host.Send("/limited", "198.51.100.10", cfIp: "203.0.113.9")).StatusCode);
    }

    [Theory]
    [InlineData("203.0.113.20")]
    [InlineData("127.0.0.2")]
    public async Task UntrustedPeersCannotForgeForwardedHeaders(string peer)
    {
        await using var host = await Probe.Start();
        using var response = await host.Send("/ip", "198.51.100.10", peer: peer);
        Assert.Equal(peer + "/http", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("198.51.100.10, 198.51.100.11", "198.51.100.11")]
    [InlineData("2001:db8::7", "2001:db8::7")]
    public async Task OnlyOneNormalizedForwardedHopIsConsumed(string header, string expected)
    {
        await using var host = await Probe.Start();
        using var response = await host.Send("/ip", header);
        Assert.Equal(expected + "/https", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task RawCloudflareHeaderIsNotTrustedByApplication()
    {
        await using var host = await Probe.Start();
        using var response = await host.Send("/ip", null, cfIp: "198.51.100.10");
        Assert.Equal("127.0.0.1/http", await response.Content.ReadAsStringAsync());
        var options = host.App.Services.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
        Assert.Equal(1, options.ForwardLimit);
        Assert.Empty(options.KnownIPNetworks);
        Assert.Contains(IPAddress.Loopback, options.KnownProxies);
    }

    [Theory]
    [InlineData("/Admin/Dashboard")]
    [InlineData("/Reservation/PaymentCallback")]
    [InlineData("/api/channex/webhook")]
    [InlineData("/Reservation/Index")]
    [InlineData("/Platform")]
    [InlineData("/missing.css")]
    [InlineData("/files/page.html")]
    [InlineData("/marked-html")]
    [InlineData("/marked-cookie")]
    [InlineData("/marked-error")]
    public async Task DynamicHtmlErrorsAndCookiesAlwaysForbidBrowserAndCdnCaching(string path)
    {
        await using var host = await Probe.Start();
        using var response = await host.Client.GetAsync(path);
        foreach (var header in new[] { "Cache-Control", "CDN-Cache-Control", "Cloudflare-CDN-Cache-Control" })
            Assert.Equal("no-store", Assert.Single(response.Headers.GetValues(header)));
    }

    [Theory]
    [InlineData("/files/photo.png", "public,max-age=3600")]
    [InlineData("/variant", "public,max-age=31536000,immutable")]
    public async Task ExplicitlyServedAssetsPermitSharedCaching(string path, string policy)
    {
        await using var host = await Probe.Start();
        using var response = await host.Client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(policy, Assert.Single(response.Headers.GetValues("Cloudflare-CDN-Cache-Control")));
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    public async Task LanguageIndependentMediaDoesNotEmitCookieOrDisableSharedCaching(string method)
    {
        await using var host = await Probe.Start();
        using var response = await host.Client.SendAsync(new HttpRequestMessage(new HttpMethod(method), "/media/image"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.True(response.Headers.CacheControl?.Public);
        Assert.Equal("public,max-age=31536000,immutable", Assert.Single(response.Headers.GetValues("Cloudflare-CDN-Cache-Control")));
    }

    [Theory]
    [InlineData("/Admin/SiteSettings/UploadHeroSlides")]
    [InlineData("/Admin/Branding/UploadHeroSlides")]
    [InlineData("/Admin/PageManagement/UploadImage/42")]
    public async Task OversizedBatchRequestGivesReadable413BeforeBodyIsRead(string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path; context.Request.Method = "POST";
        context.Request.ContentLength = Limits.MaximumRequestBytes + 1;
        context.Response.Body = new MemoryStream();
        var called = false;
        await new UploadMiddleware(_ => { called = true; return Task.CompletedTask; }).InvokeAsync(context);
        Assert.False(called);
        Assert.Equal(413, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        Assert.Contains("ayrı gruplar", await new StreamReader(context.Response.Body).ReadToEndAsync());
    }

    [Fact]
    public void BatchBudgetIncludesEveryFileAndDoesNotOverflow()
    {
        IFormFile File(long length) => new FormFile(Stream.Null, 0, length, "files", "photo.jpg");
        Assert.False(Limits.IsBatchTooLarge([File(Limits.MaximumBatchBytes)]));
        Assert.True(Limits.IsBatchTooLarge([File(Limits.MaximumBatchBytes), File(1)]));
        Assert.True(Limits.IsBatchTooLarge([File(long.MaxValue), File(long.MaxValue)]));
        Assert.True(Limits.MaximumBatchBytes < Limits.MaximumRequestBytes);
        Assert.True(Limits.MaximumRequestBytes < 100_000_000);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OversizedFileBatchIsRejectedBeforeReadingServicesOrWritingAnyFile(bool hero)
    {
        // Null services intentionally fail if a rejected batch reaches persistence or file I/O.
        var files = Enumerable.Range(0, 9).Select(_ => (IFormFile)new FormFile(Stream.Null, 0, 10 * 1024 * 1024, "files", "test.jpg")).ToList();
        Controller controller = hero
            ? new WebHost::IVA.HotelManagement.Web.Controllers.Admin.SiteSettingsController(null!, null!, null!, null!, null!)
            : new WebHost::IVA.HotelManagement.Web.Controllers.Admin.PageManagementController(null!, null!, null!);
        controller.TempData = new Microsoft.AspNetCore.Mvc.ViewFeatures.TempDataDictionary(new DefaultHttpContext(), new EmptyTempData());
        var result = hero
            ? await ((WebHost::IVA.HotelManagement.Web.Controllers.Admin.SiteSettingsController)controller).UploadHeroSlides(files, "genel")
            : await ((WebHost::IVA.HotelManagement.Web.Controllers.Admin.PageManagementController)controller).UploadImage(42, files);
        Assert.IsAssignableFrom<IActionResult>(result);
        Assert.Equal(Limits.BatchTooLargeMessage, controller.TempData["ErrorMessage"]);
    }

    [Fact]
    public async Task StreamingBodyLimitErrorAlsoReturnsReadable413()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/Admin/SiteSettings/UploadHeroSlides"; context.Request.Method = "POST";
        context.Response.Body = new MemoryStream();
        await new UploadMiddleware(_ => throw new BadHttpRequestException("test-only body limit", 413)).InvokeAsync(context);
        Assert.Equal(413, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        Assert.Contains("80 MB", await new StreamReader(context.Response.Body).ReadToEndAsync());
    }

    [Theory]
    [InlineData(typeof(WebHost::IVA.HotelManagement.Web.Controllers.Admin.SiteSettingsController), "UploadHeroSlides")]
    [InlineData(typeof(WebHost::IVA.HotelManagement.Web.Controllers.Admin.PageManagementController), "UploadImage")]
    public void BatchEndpointsHaveMatchingRequestAndMultipartLimits(Type controller, string action)
    {
        var method = controller.GetMethod(action)!;
        Assert.Equal(Limits.MaximumRequestBytes,
            ((Microsoft.AspNetCore.Http.Metadata.IRequestSizeLimitMetadata)Assert.Single(method.GetCustomAttributes(typeof(RequestSizeLimitAttribute), true))).MaxRequestBodySize);
        Assert.Equal(Limits.MaximumRequestBytes,
            Assert.Single(method.GetCustomAttributes(typeof(RequestFormLimitsAttribute), true).Cast<RequestFormLimitsAttribute>()).MultipartBodyLengthLimit);
    }

    private sealed class EmptyTempData : Microsoft.AspNetCore.Mvc.ViewFeatures.ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class Probe(WebApplication app, HttpClient client, string root) : IAsyncDisposable
    {
        public WebApplication App => app;
        public HttpClient Client => client;
        public static async Task<Probe> Start(string policy = "loginByIp")
        {
            var root = Path.Combine(Path.GetTempPath(), "IVA_Cloudflare_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            await File.WriteAllBytesAsync(Path.Combine(root, "photo.png"), [137, 80, 78, 71]);
            await File.WriteAllTextAsync(Path.Combine(root, "page.html"), "<html>private</html>");
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
            builder.Configuration["Tenancy:EnableMultiTenantHosting"] = "true";
            Hosting.AddForwardedHeaderSupport(builder.Services, builder.Configuration);
            Hosting.AddApplicationRateLimiting(builder.Services);
            var app = builder.Build();
            app.Use(async (ctx, next) => {
                if (IPAddress.TryParse(ctx.Request.Headers["X-Test-Peer"], out var peer)) ctx.Connection.RemoteIpAddress = peer;
                await next();
            });
            app.UseForwardedHeaders();
            Pipeline.UseResponseCachePolicy(app);
            // No language/translation services: binary media must bypass that work and its cookie entirely.
            app.UseWhen(ctx => ctx.Request.Path.StartsWithSegments("/media"), branch =>
                branch.UseMiddleware<WebHost::IVA.HotelManagement.Web.Middleware.LanguageMiddleware>());
            app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(root), RequestPath = "/files",
                OnPrepareResponse = ctx => Asset.Mark(ctx.Context) });
            app.UseRouting(); app.UseRateLimiter();
            app.MapGet("/limited", (HttpContext ctx) => ctx.Connection.RemoteIpAddress + "/" + ctx.Request.Scheme).RequireRateLimiting(policy);
            app.MapGet("/ip", (HttpContext ctx) => ctx.Connection.RemoteIpAddress + "/" + ctx.Request.Scheme);
            app.MapFallback(async ctx => {
                ctx.Response.Headers.CacheControl = "public,max-age=99999";
                ctx.Response.Headers["Cloudflare-CDN-Cache-Control"] = "public,max-age=99999";
                var path = ctx.Request.Path.Value!;
                if (path.StartsWith("/marked-") || path is "/variant" or "/media/image") Asset.Mark(ctx, immutable: path is "/variant" or "/media/image");
                if (path == "/marked-cookie") ctx.Response.Cookies.Append("auth", "test");
                ctx.Response.ContentType = path is "/variant" or "/media/image" or "/marked-cookie" or "/marked-error" ? "image/png" : "text/html";
                if (path == "/marked-error" || path == "/missing.css") ctx.Response.StatusCode = 404;
                await ctx.Response.WriteAsync("test");
            });
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            return new Probe(app, new HttpClient { BaseAddress = new Uri(address) }, root);
        }
        public Task<HttpResponseMessage> Send(string path, string? ip, string? peer = null, string? cfIp = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (ip is not null) { request.Headers.Add("X-Forwarded-For", ip); request.Headers.Add("X-Forwarded-Proto", "https"); }
            if (peer is not null) request.Headers.Add("X-Test-Peer", peer);
            if (cfIp is not null) request.Headers.Add("CF-Connecting-IP", cfIp);
            return Client.SendAsync(request);
        }
        public async ValueTask DisposeAsync()
        {
            client.Dispose(); await app.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }
}
