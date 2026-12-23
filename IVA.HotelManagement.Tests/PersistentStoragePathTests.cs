extern alias WebHost;

using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using PersistentStoragePaths = WebHost::IVA.HotelManagement.Web.Services.PersistentStoragePaths;
using WebPipeline = WebHost::IVA.HotelManagement.Web.Extensions.ApplicationBuilderExtensions;
using WebTenantRequest = WebHost::IVA.HotelManagement.Web.Tenancy.TenantRequest;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class PersistentStoragePathTests
{
    [Fact]
    public async Task ConfiguredMediaAndKeysSurviveSeparatePublishDirectories()
    {
        using var fs = new TempDirectory();
        var releaseA = fs.Make("release-a");
        var releaseB = fs.Make("release-b");
        var media = fs.PathFor("persistent", "uploads");
        var keys = fs.PathFor("persistent", "keys");
        var config = Configuration(media, keys);
        var first = PersistentStoragePaths.Resolve(config, Environment(releaseA));
        var tenant = new MediaTenant(Guid.NewGuid());
        var uploader = new FileUploadService(System.IO.Path.Combine(releaseA, "wwwroot"), tenant,
            uploadsRootPath: first.UploadsPath);
        var photo = TestMedia.Jpeg();
        var result = await uploader.UploadImageAsync(new MemoryStream(photo), "photo.jpg", "rooms");
        Assert.StartsWith($"/uploads/tenants/{tenant.Tenant.Id:N}/rooms/", result.FilePath);
        var physical = System.IO.Path.Combine(media, result.FilePath["/uploads/".Length..].Replace('/', System.IO.Path.DirectorySeparatorChar));
        Assert.Equal(photo, await File.ReadAllBytesAsync(physical));
        Assert.False(File.Exists(System.IO.Path.Combine(releaseA, "wwwroot", result.FilePath.TrimStart('/'))));
        Assert.False(new FileUploadService(System.IO.Path.Combine(releaseB, "wwwroot"),
            new MediaTenant(Guid.NewGuid()), uploadsRootPath: first.UploadsPath).DeleteImage(result.FilePath));

        var protectedValue = Protect(first.DataProtectionKeysPath, "secret");
        var second = PersistentStoragePaths.Resolve(config, Environment(releaseB));
        Assert.Equal("secret", Unprotect(second.DataProtectionKeysPath, protectedValue));
        Assert.True(new FileUploadService(System.IO.Path.Combine(releaseB, "wwwroot"), tenant,
            uploadsRootPath: second.UploadsPath).DeleteImage(result.FilePath));
        Assert.False(File.Exists(physical));
    }

    [Fact]
    public async Task MissingConfigurationKeepsOriginalPublishLocalLocations()
    {
        using var fs = new TempDirectory();
        var release = fs.Make("release");
        var paths = PersistentStoragePaths.Resolve(Configuration(), Environment(release));
        Assert.Equal(System.IO.Path.Combine(release, "wwwroot", "uploads"), paths.UploadsPath);
        Assert.Equal(System.IO.Path.Combine(release, "App_Data", "DataProtection-Keys"), paths.DataProtectionKeysPath);
        var tenant = new MediaTenant(Guid.NewGuid());
        var result = await new FileUploadService(System.IO.Path.Combine(release, "wwwroot"), tenant,
            uploadsRootPath: paths.UploadsPath).UploadImageAsync(new MemoryStream(TestMedia.Jpeg()), "old.jpg", "site");
        Assert.True(File.Exists(System.IO.Path.Combine(release, "wwwroot", result.FilePath.TrimStart('/'))));
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("overlap")]
    public void InvalidConfiguredPathFailsBeforeCreatingStorage(string kind)
    {
        using var fs = new TempDirectory();
        var release = fs.Make("release");
        var media = kind == "relative" ? "media/uploads" : System.IO.Path.Combine(release, "wwwroot", "uploads");
        var keys = fs.PathFor("persistent", "keys");
        Assert.Throws<InvalidOperationException>(() => PersistentStoragePaths.Resolve(
            Configuration(media, keys), Environment(release)));
        Assert.False(Directory.Exists(keys));
    }

    [Fact]
    public void ExistingReparseParentOfConfiguredStorageFailsFast()
    {
        using var fs = new TempDirectory();
        var release = fs.Make("release");
        var link = fs.PathFor("storage-link");
        fs.Link(link, release);
        Assert.Throws<InvalidOperationException>(() => PersistentStoragePaths.Resolve(
            Configuration(System.IO.Path.Combine(link, "uploads"), fs.PathFor("keys")), Environment(release)));
    }

    [Fact]
    public void MediaAndKeyDirectoriesCannotOverlap()
    {
        using var fs = new TempDirectory();
        var release = fs.Make("release");
        var media = fs.PathFor("persistent", "uploads");
        var keys = System.IO.Path.Combine(media, "keys");
        Assert.Throws<InvalidOperationException>(() => PersistentStoragePaths.Resolve(
            Configuration(media, keys), Environment(release)));
        Assert.False(Directory.Exists(media));
    }

    [Fact]
    public void LinkedCurrentReleaseAcceptsExternalStorageButRejectsPhysicalPublishPath()
    {
        using var fs = new TempDirectory();
        var release = fs.Make("release");
        fs.Make("release", "wwwroot");
        var current = fs.PathFor("current");
        fs.Link(current, release);
        var keys = fs.PathFor("persistent", "keys");
        var media = fs.PathFor("persistent", "uploads");
        var paths = PersistentStoragePaths.Resolve(Configuration(media, keys), Environment(current));
        Assert.Equal(media, paths.UploadsPath);
        Assert.Throws<InvalidOperationException>(() => PersistentStoragePaths.Resolve(
            Configuration(System.IO.Path.Combine(release, "uploads"), keys), Environment(current)));
    }

    [Fact]
    public async Task MediaServiceRejectsLinkedTenantFolderAndCannotTouchOutsideSentinel()
    {
        using var fs = new TempDirectory();
        var media = fs.Make("persistent", "uploads");
        var outside = fs.Make("outside");
        var tenant = new MediaTenant(Guid.NewGuid());
        var tenantParent = System.IO.Path.Combine(media, "tenants");
        Directory.CreateDirectory(tenantParent);
        fs.Link(System.IO.Path.Combine(tenantParent, tenant.Tenant.Id.ToString("N")), outside);
        var sentinel = System.IO.Path.Combine(outside, "sentinel.jpg");
        await File.WriteAllBytesAsync(sentinel, [9]);
        var service = new FileUploadService(fs.PathFor("release", "wwwroot"), tenant, uploadsRootPath: media);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.UploadImageAsync(new MemoryStream(TestMedia.Jpeg()), "new.jpg", "rooms"));
        Assert.False(service.DeleteImage($"/uploads/tenants/{tenant.Tenant.Id:N}/sentinel.jpg"));
        Assert.Equal(new byte[] { 9 }, await File.ReadAllBytesAsync(sentinel));
    }

    [Fact]
    public async Task ApplicationMediaHttpBranchServesOnlyOwnPersistentFileWithoutWebrootFallback()
    {
        using var fs = new TempDirectory();
        var release = fs.Make("release");
        fs.Make("release", "wwwroot");
        var media = fs.Make("persistent", "uploads");
        var keys = fs.PathFor("persistent", "keys");
        var tenant = new MediaTenant(Guid.NewGuid());
        var foreign = Guid.NewGuid();
        var own = $"/uploads/tenants/{tenant.Id:N}/rooms/photo.jpg";
        var foreignUrl = $"/uploads/tenants/{foreign:N}/rooms/photo.jpg";
        var ownPhysical = System.IO.Path.Combine(media, own["/uploads/".Length..].Replace('/', System.IO.Path.DirectorySeparatorChar));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(ownPhysical)!);
        await File.WriteAllBytesAsync(ownPhysical, [1, 2, 3]);
        var foreignPhysical = System.IO.Path.Combine(media, foreignUrl["/uploads/".Length..].Replace('/', System.IO.Path.DirectorySeparatorChar));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(foreignPhysical)!);
        await File.WriteAllBytesAsync(foreignPhysical, [4]);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = release,
            EnvironmentName = "Development"
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storage:UploadsPath"] = media,
            ["Storage:DataProtectionKeysPath"] = keys
        });
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(PersistentStoragePaths.Resolve(builder.Configuration, builder.Environment));
        builder.Services.AddAuthentication();
        builder.Services.AddAuthorization();
        builder.Services.AddDistributedMemoryCache();
        builder.Services.AddSession();
        builder.Services.AddRateLimiter(_ => { });
        builder.Services.AddDbContext<ApplicationDbContext>(o => o.UseInMemoryDatabase(Guid.NewGuid().ToString("N")));
        builder.Services.AddScoped<TenantContext>();
        builder.Services.AddScoped<TenantCatalogService>();
        builder.Services.AddScoped<TenantAccessService>();
        builder.Services.AddScoped<WebTenantRequest>();
        builder.Services.AddScoped<ITenantContext>(_ => tenant);
        await using var app = builder.Build();
        WebPipeline.UseApplicationPipeline(app);
        var pipeline = ((IApplicationBuilder)app).Build();

        var ownResponse = await Get(pipeline, app.Services, own);
        Assert.Equal(200, ownResponse.Status);
        Assert.Equal(new byte[] { 1, 2, 3 }, ownResponse.Body);
        Assert.Equal(404, (await Get(pipeline, app.Services, foreignUrl)).Status);

        var linkedRoom = System.IO.Path.Combine(media, "tenants", tenant.Id.ToString("N"), "linked");
        var outside = fs.Make("outside");
        await File.WriteAllBytesAsync(System.IO.Path.Combine(outside, "escape.jpg"), [9]);
        fs.Link(linkedRoom, outside);
        Assert.Equal(404, (await Get(pipeline, app.Services,
            $"/uploads/tenants/{tenant.Id:N}/linked/escape.jpg")).Status);

        File.Delete(ownPhysical);
        var shadow = System.IO.Path.Combine(release, "wwwroot", own.TrimStart('/').Replace('/', System.IO.Path.DirectorySeparatorChar));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(shadow)!);
        await File.WriteAllBytesAsync(shadow, [8]);
        Assert.Equal(404, (await Get(pipeline, app.Services, own)).Status);
    }

    private static async Task<(int Status, byte[] Body)> Get(RequestDelegate pipeline, IServiceProvider services, string path)
    {
        using var scope = services.CreateScope();
        using var body = new MemoryStream();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        http.Request.Method = "GET";
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("hotel.test");
        http.Request.Path = path;
        http.Response.Body = body;
        await pipeline(http);
        return (http.Response.StatusCode, body.ToArray());
    }

    private static IConfiguration Configuration(string? media = null, string? keys = null)
    {
        var values = new Dictionary<string, string?>();
        if (media is not null) values["Storage:UploadsPath"] = media;
        if (keys is not null) values["Storage:DataProtectionKeysPath"] = keys;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static IWebHostEnvironment Environment(string contentRoot) => new MediaEnvironment
    {
        ContentRootPath = contentRoot,
        WebRootPath = System.IO.Path.Combine(contentRoot, "wwwroot")
    };

    private static string Protect(string keyDirectory, string value)
    {
        using var provider = new ServiceCollection().AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(keyDirectory))
            .SetApplicationName("IVA.HotelManagement")
            .Services.BuildServiceProvider();
        return provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("storage-test").Protect(value);
    }

    private static string Unprotect(string keyDirectory, string value)
    {
        using var provider = new ServiceCollection().AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(keyDirectory))
            .SetApplicationName("IVA.HotelManagement")
            .Services.BuildServiceProvider();
        return provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("storage-test").Unprotect(value);
    }

    private sealed record MediaTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "hotel", "Hotel");
        public TenantRole? Role => null;
        public string? UserId => null;
    }

    private sealed class MediaEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "IVA.HotelManagement";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = "";
        public string EnvironmentName { get; set; } = "Production";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = "";
    }

    private sealed class TempDirectory : IDisposable
    {
        private readonly string _root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "IVA_Storage_" + Guid.NewGuid().ToString("N"));
        private readonly List<string> _links = [];
        public TempDirectory() => Directory.CreateDirectory(_root);
        public string PathFor(params string[] segments) => segments.Aggregate(_root, System.IO.Path.Combine);
        public string Make(params string[] segments)
        {
            var path = PathFor(segments);
            Directory.CreateDirectory(path);
            return path;
        }
        public void Link(string link, string target)
        {
            if (OperatingSystem.IsWindows())
            {
                using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe")
                {
                    Arguments = $"/d /c mklink /J \"{link}\" \"{target}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                })!;
                process.WaitForExit();
                Assert.Equal(0, process.ExitCode);
            }
            else Directory.CreateSymbolicLink(link, target);
            _links.Add(link);
        }
        public void Dispose()
        {
            foreach (var link in _links) Directory.Delete(link);
            Directory.Delete(_root, true);
        }
    }
}
