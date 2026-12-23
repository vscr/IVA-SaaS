extern alias WebHost;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Events;
using Serilog.Parsing;
using Xunit;
using OperationalLogFormatter = WebHost::IVA.HotelManagement.Web.Infrastructure.OperationalLogFormatter;
using UploadLimits = WebHost::IVA.HotelManagement.Web.Infrastructure.UploadLimits;

namespace IVA.HotelManagement.Tests;

// Prova Otel canlı testinin (03.11.2026, f70b312 öncesi 13e4e50) bulguları.
public sealed class ProvaLiveTestFindingsTests
{
    // Bulgu 2: production journal'da neden okunamıyordu; şablon, kategori ve hata türü artık görünür, değerler asla.
    [Fact]
    public void ProductionLogLineNamesTheFailureWithoutRenderingValues()
    {
        const string secret = "guest@example.test";
        var line = Format(new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Error, new InvalidOperationException(secret),
            new MessageTemplateParser().Parse("Tenant job failed: {Job}, {TenantId}, {ErrorType}"),
            [new LogEventProperty("Job", new ScalarValue("ChannexWorker")),
             new LogEventProperty("TenantId", new ScalarValue(secret)),
             new LogEventProperty("ErrorType", new ScalarValue("ChannexStagingException")),
             new LogEventProperty("SourceContext", new ScalarValue("IVA.HotelManagement.Infrastructure.Services.Tenancy.TenantJobDispatcher")),
             new LogEventProperty("EventId", new StructureValue([new LogEventProperty("Id", new ScalarValue(42))]))]));

        Assert.StartsWith("<3>{", line);
        Assert.DoesNotContain(secret, line);
        using var json = JsonDocument.Parse(line[3..]);
        var root = json.RootElement;
        Assert.Equal("iva-operational-log-v2", root.GetProperty("format").GetString());
        Assert.Equal("Tenant job failed: {Job}, {TenantId}, {ErrorType}", root.GetProperty("template").GetString());
        Assert.Equal("IVA.HotelManagement.Infrastructure.Services.Tenancy.TenantJobDispatcher", root.GetProperty("category").GetString());
        Assert.Equal(42, root.GetProperty("eventId").GetInt32());
        Assert.Equal("System.InvalidOperationException", root.GetProperty("errorType").GetString());
        Assert.Equal("ChannexWorker", root.GetProperty("detail").GetProperty("Job").GetString());
        Assert.Equal("ChannexStagingException", root.GetProperty("detail").GetProperty("ErrorType").GetString());
    }

    // H-1 (06.11.2026): the journal line must say which hotel failed and why, but only in safe shapes: TenantId as a
    // GUID, Reason as one line of at most 300 characters. Anything else is dropped, never cleaned and printed.
    [Fact]
    public void ProductionLogLineNamesTheHotelAndReasonOnlyInSafeShapes()
    {
        var tenant = Guid.Parse("0269ab4d-3782-44f5-9721-db6adbab5638");
        const string reason = "Channex HTTP 422 (validation_error). API erişimini ve gönderilen alanları kontrol edin.";
        var template = new MessageTemplateParser().Parse("Tenant job failed: {Job}, {TenantId}, {ErrorType}, {Reason}");
        LogEvent Event(object? tenantId, string? why) => new(DateTimeOffset.UtcNow, LogEventLevel.Error, null, template,
            [new LogEventProperty("Job", new ScalarValue("ChannexWorker")),
             new LogEventProperty("TenantId", new ScalarValue(tenantId)),
             new LogEventProperty("ErrorType", new ScalarValue("ChannexStagingException")),
             new LogEventProperty("Reason", new ScalarValue(why))]);

        using (var safe = JsonDocument.Parse(Format(Event(tenant, reason))[3..]))
        {
            var detail = safe.RootElement.GetProperty("detail");
            Assert.Equal(tenant.ToString("D"), detail.GetProperty("TenantId").GetString());
            Assert.Equal(reason, detail.GetProperty("Reason").GetString());
        }
        using (var text = JsonDocument.Parse(Format(Event(tenant.ToString("D"), new string('x', 400)))[3..]))
        {
            var detail = text.RootElement.GetProperty("detail");
            Assert.Equal(tenant.ToString("D"), detail.GetProperty("TenantId").GetString());
            Assert.Equal(300, detail.GetProperty("Reason").GetString()!.Length);
        }
        var forged = Format(Event("guest@example.test", "ok\n<3>FORGED"));
        Assert.Single(forged.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.DoesNotContain("guest@example.test", forged);
        Assert.DoesNotContain("FORGED", forged);
        using var dropped = JsonDocument.Parse(forged[3..]);
        Assert.False(dropped.RootElement.GetProperty("detail").TryGetProperty("TenantId", out _));
        Assert.False(dropped.RootElement.GetProperty("detail").TryGetProperty("Reason", out _));
    }

    [Fact]
    public void ForgedTemplateOrCategoryIsDroppedNotPrinted()
    {
        var line = Format(new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Warning, null,
            new MessageTemplateParser().Parse("x\n<3>FORGED"),
            [new LogEventProperty("SourceContext", new ScalarValue("not a type; drop table")),
             new LogEventProperty("Job", new ScalarValue("a b"))]));
        Assert.Single(line.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.DoesNotContain("FORGED", line);
        using var json = JsonDocument.Parse(line[3..]);
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("template").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("category").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("detail").ValueKind);
    }

    // Şablon olduğu gibi journal'a gider; değerle kurulmuş şablon kişisel veri sızdırır.
    [Fact]
    public void ProductCodeNeverBuildsLogTemplatesFromData()
    {
        var call = @"(\.Log(Trace|Debug|Information|Warning|Error|Critical)|\bLog\.(Verbose|Debug|Information|Warning|Error|Fatal))\(";
        var offenders = new[] { "IVA.HotelManagement.Web", "IVA.HotelManagement.Application", "IVA.HotelManagement.Infrastructure", "IVA.HotelManagement.Core" }
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), project), "*.cs", SearchOption.AllDirectories))
            .Where(file => !Regex.IsMatch(file, @"[\\/](bin|obj|Migrations)[\\/]"))
            .SelectMany(file => File.ReadLines(file).Select(line => (file, line)))
            .Where(x => Regex.IsMatch(x.line, call + @"(\w+,\s*)?(\$""|""[^""]*""\s*\+|string\.Format)"))
            .Select(x => Path.GetFileName(x.file) + ": " + x.line.Trim())
            .ToList();
        Assert.Empty(offenders);
    }

    // Bulgu 3: uzantısı .jpg olan metin kabul ediliyordu; içerik imzası ve çözümlenebilirlik artık şart, dosya diske kalmaz.
    [Theory]
    [InlineData("fake.jpg", "bu bir resim değil")]
    [InlineData("fake.png", "<html><script>alert(1)</script></html>")]
    [InlineData("fake.webp", "RIFF0000WEBPVP8 kırık")]
    [InlineData("fake.mp4", "%PDF-1.7 video değil")]
    public async Task FileNamedLikeMediaButNotMediaIsRejectedAndRemoved(string name, string content)
    {
        using var folder = new TempFolder();
        var service = new FileUploadService(folder.Path, new HotelTenant(Guid.NewGuid()));
        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            service.UploadImageAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content)), name, "rooms"));
        Assert.Equal(FileUploadService.InvalidContent, FileUploadService.RejectionMessage(error));
        Assert.Empty(Directory.GetFiles(folder.Path, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task RealImageIsAcceptedEvenWhenItsExtensionNamesAnotherImageType()
    {
        using var folder = new TempFolder();
        var service = new FileUploadService(folder.Path, new HotelTenant(Guid.NewGuid()));
        using var png = new ImageMagick.MagickImage(ImageMagick.MagickColors.Red, 4, 4);
        var uploaded = await service.UploadImageAsync(new MemoryStream(png.ToByteArray(ImageMagick.MagickFormat.Png)), "camera.jpg", "rooms");
        Assert.True(File.Exists(Path.Combine(folder.Path, uploaded.FilePath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar))));
    }

    // Bulgu 3-4: toplu yüklemede kötü dosya diğerlerini düşürmez ve adıyla bildirilir.
    [Fact]
    public async Task RoomUploadKeepsTheGoodFilesAndNamesTheRejectedOnes()
    {
        using var folder = new TempFolder();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new ApplicationDbContext(options, SingleTenantCompatibility.CreateContext());
        db.Rooms.Add(new Room { Id = 5, RoomCode = "101", Name = "Oda 101" });
        await db.SaveChangesAsync();
        var service = new RoomImageService(db, new FileUploadService(folder.Path, new HotelTenant(Guid.NewGuid())));
        var photo = TestMedia.Jpeg();

        var result = await service.UploadImagesAsync(5,
        [
            new ImageUploadItem { FileName = "iyi.jpg", FileSize = photo.Length, Stream = new MemoryStream(photo) },
            new ImageUploadItem { FileName = "sahte.jpg", FileSize = 4, Stream = new MemoryStream("text"u8.ToArray()) },
            new ImageUploadItem { FileName = "belge.pdf", FileSize = 4, Stream = new MemoryStream("%PDF"u8.ToArray()) }
        ]);

        Assert.True(result.Success);
        Assert.Equal(1, result.Uploaded);
        Assert.Contains("sahte.jpg", result.Error);
        Assert.Contains("belge.pdf", result.Error);
        Assert.DoesNotContain("iyi.jpg", result.Error);
        var stored = Assert.Single(await db.RoomImages.ToListAsync());
        Assert.True(stored.IsCover);
        Assert.Single(Directory.GetFiles(folder.Path, "*", SearchOption.AllDirectories));
    }

    // Bulgu 4: istemci sınırları sunucu sabitlerinden okunur; kayıp-mesajlı donma base64 önizlemeden geliyordu.
    [Fact]
    public void RoomMediaPageUsesServerLimitsAndObjectUrlPreviews()
    {
        var view = File.ReadAllText(Path.Combine(RepositoryRoot(), "IVA.HotelManagement.Web", "Views", "Admin", "RoomManagement", "Images.cshtml"));
        Assert.DoesNotContain("readAsDataURL", view);
        Assert.Contains("URL.createObjectURL", view);
        Assert.Contains("FileUploadService.MaxImageSize", view);
        Assert.Contains("FileUploadService.MaxVideoSize", view);
        Assert.Contains("UploadLimits.MaximumBatchBytes", view);
        Assert.True(FileUploadService.MaxVideoSize <= UploadLimits.MaximumBatchBytes);
        Assert.True(UploadLimits.MaximumBatchBytes < UploadLimits.MaximumRequestBytes);
    }

    // Bulgu 12: logo/tesis fotoğrafında istek sınırı dosya sınırına eşitti; 10 MB'a yakın dosya mesajsız 413 alıyordu.
    [Theory]
    [InlineData("/Admin/SiteSettings/UploadBrandImage")]
    [InlineData("/Admin/SiteSettings/UploadAboutImage")]
    [InlineData("/Admin/Branding/UploadBrandImage")]
    [InlineData("/admin/branding/UploadAboutImage")]
    public async Task SingleImageFormsLeaveRoomForMultipartAndExplainOversize(string path)
    {
        Assert.True(UploadLimits.SingleImageRequestBytes >= FileUploadService.MaxImageSize + 1024 * 1024);
        var action = path[(path.LastIndexOf('/') + 1)..];
        var limit = typeof(WebHost::IVA.HotelManagement.Web.Controllers.Admin.SiteSettingsController).GetMethod(action)!
            .GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute), false)
            .Cast<Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute>().Single();
        Assert.Equal(UploadLimits.SingleImageRequestBytes, ((Microsoft.AspNetCore.Http.Metadata.IRequestSizeLimitMetadata)limit).MaxRequestBodySize);

        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = path;
        context.Request.ContentLength = UploadLimits.SingleImageRequestBytes + 1;
        context.Response.Body = new MemoryStream();
        var called = false;
        await new WebHost::IVA.HotelManagement.Web.Middleware.UploadRequestLimitMiddleware(_ => { called = true; return Task.CompletedTask; })
            .InvokeAsync(context);
        Assert.False(called);
        Assert.Equal(413, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        Assert.Equal(UploadLimits.SingleImageTooLargeMessage, await new StreamReader(context.Response.Body).ReadToEndAsync());
    }

    // Bulgu 6: nullable bağlamda `string nameEn` MVC'de örtük [Required] olur; boş EN/AR kayıt sessizce düşüyordu.
    [Theory]
    [InlineData("Create")]
    [InlineData("Edit")]
    public void FeatureCatalogSaveDoesNotImplicitlyRequireOptionalTranslations(string action)
    {
        var post = typeof(WebHost::IVA.HotelManagement.Web.Controllers.Admin.FeatureCatalogController).GetMethods()
            .Single(m => m.Name == action && m.GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.HttpPostAttribute), false).Length > 0);
        var nullability = new System.Reflection.NullabilityInfoContext();
        var required = post.GetParameters().Where(p => p.ParameterType == typeof(string)
            && nullability.Create(p).WriteState != System.Reflection.NullabilityState.Nullable).Select(p => p.Name).ToList();
        Assert.Empty(required);
        foreach (var view in new[] { "Create", "Edit" })
            Assert.Contains("Kaydedilmedi:", File.ReadAllText(Path.Combine(RepositoryRoot(), "IVA.HotelManagement.Web", "Views", "Admin", "FeatureCatalog", view + ".cshtml")));
    }

    // Bulgu 9: başka sekmede AR açılınca dil çerezi "ar" oluyor, prefix'siz TR form POST'u AR onay sayfası dönüyordu.
    [Theory]
    [InlineData("POST", "/Reservation/Create", "ar", "tr", "/Reservation/Create")]
    [InlineData("POST", "/ar/Reservation/Create", "tr", "ar", "/Reservation/Create")]
    [InlineData("POST", "/en/Reservation/Quote", "ar", "en", "/Reservation/Quote")]
    [InlineData("GET", "/Reservation/Create", "ar", "tr", "/Reservation/Create")]
    public async Task RequestLanguageComesFromTheUrlNotFromAnotherTabsCookie(string method, string path, string cookie, string expected, string routed)
    {
        var languages = new Dictionary<string, LanguageDto>
        {
            ["tr"] = new() { Code = "tr", NativeName = "Türkçe", IsActive = true, IsDefault = true },
            ["en"] = new() { Code = "en", NativeName = "English", IsActive = true },
            ["ar"] = new() { Code = "ar", NativeName = "العربية", IsActive = true, IsRtl = true }
        };
        var services = new ServiceCollection();
        services.AddSingleton(ArgsStub.For<ILanguageService>((m, a) => m.Name switch
            {
                nameof(ILanguageService.GetLanguageByCodeAsync) => Task.FromResult(languages.GetValueOrDefault((string)a[0]!)),
                nameof(ILanguageService.GetActiveLanguagesAsync) => Task.FromResult(languages.Values.ToList()),
                _ => throw new InvalidOperationException(m.Name)
            }));
        services.AddSingleton(ArgsStub.For<ITranslationService>((m, a) => m.Name == nameof(ITranslationService.GetTranslationsForLanguageAsync)
                ? Task.FromResult(new Dictionary<string, string> { ["lang"] = (string)a[0]! })
                : throw new InvalidOperationException(m.Name)));
        var context = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider()
        };
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.Headers.Cookie = "lang=" + cookie;
        string? seenPath = null;
        await new WebHost::IVA.HotelManagement.Web.Middleware.LanguageMiddleware(ctx => { seenPath = ctx.Request.Path; return Task.CompletedTask; })
            .InvokeAsync(context);

        Assert.Equal(expected, context.Items["Lang"]);
        Assert.Equal(expected == "ar", context.Items["IsRtl"]);
        Assert.Equal(expected, ((Dictionary<string, string>)context.Items["Translations"]!)["lang"]);
        Assert.Equal(routed, seenPath);
    }

    public class ArgsStub : System.Reflection.DispatchProxy
    {
        public Func<System.Reflection.MethodInfo, object?[], object?> Handler = null!;
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args) => Handler(method!, args ?? []);
        public static T For<T>(Func<System.Reflection.MethodInfo, object?[], object?> handler) where T : class
        {
            var proxy = Create<T, ArgsStub>();
            ((ArgsStub)(object)proxy).Handler = handler;
            return proxy;
        }
    }

    // Bulgu 10: ayarlardaki alt bilgi metni yalnız yazılıyor, hiçbir sayfada okunmuyordu.
    [Fact]
    public void FooterTextSettingReachesTheTurkishSiteFooter()
    {
        var layout = File.ReadAllText(Path.Combine(RepositoryRoot(), "IVA.HotelManagement.Web", "Views", "Shared", "_Layout.cshtml"));
        Assert.Contains("allSettings.GetValueOrDefault(\"footer_text\")", layout);
        Assert.Contains("string.IsNullOrEmpty(footerText) ? T[\"home.about.text\"] : footerText", layout);
    }

    // Bulgu 11: Türkçe sitede sabit hat ve yurt dışı numarası reddediliyordu; kural sunucu ile istemcide aynı.
    [Theory]
    [InlineData("0532 123 45 67", "tr", true)]
    [InlineData("+90 532 123 45 67", "tr", true)]
    [InlineData("0242 123 45 67", "tr", true)]
    [InlineData("(0312) 444 55 66", "tr", true)]
    [InlineData("0850 222 33 44", "tr", true)]
    [InlineData("0090 216 555 66 77", "tr", true)]
    [InlineData("+44 20 7946 0958", "tr", true)]
    [InlineData("0049 30 1234567", "tr", true)]
    [InlineData("0123 456 78 90", "tr", false)]
    [InlineData("0532 123 45", "tr", false)]
    [InlineData("+90 532 123 45", "tr", false)]
    [InlineData("0532-abc-4567", "tr", false)]
    [InlineData("+44 20 7946 0958", "en", true)]
    [InlineData("0532 123 45 67", "ar", true)]
    [InlineData("1234567", "en", false)]
    public void GuestPhoneRuleAcceptsLandlinesAndForeignNumbers(string phone, string lang, bool valid) =>
        Assert.Equal(valid, IVA.HotelManagement.Core.Helpers.GuestPhoneRule.IsValid(phone, lang));

    [Fact]
    public void GuestPhoneMessageSaysWhatIsExpected()
    {
        var root = RepositoryRoot();
        var seed = File.ReadAllText(Path.Combine(root, "IVA.HotelManagement.Infrastructure", "Data", "LanguageSeedData.cs"));
        Assert.Contains("Tri(\"validation.phone_format\"", seed);
        Assert.Contains("0242 123 45 67", seed);
        Assert.Contains("_translator[\"validation.phone_format\"]",
            File.ReadAllText(Path.Combine(root, "IVA.HotelManagement.Web", "Controllers", "ReservationController.cs")));
        Assert.Contains("J(\"validation.phone_format\")",
            File.ReadAllText(Path.Combine(root, "IVA.HotelManagement.Web", "Views", "Reservation", "CreateWizard.cshtml")));
        Assert.Contains("indexOf('850') === 0",
            File.ReadAllText(Path.Combine(root, "IVA.HotelManagement.Web", "wwwroot", "js", "pages", "reservation-wizard.js")));
    }

    private sealed record HotelTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "hotel", "Hotel");
        public TenantRole? Role => null;
        public string? UserId => null;
    }

    private sealed class TempFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "iva-prova-" + Guid.NewGuid().ToString("N"))).FullName;
        public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
    }

    internal static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "IVA.HotelManagement.Web"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static string Format(LogEvent value)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        new OperationalLogFormatter().Format(value, writer);
        return writer.ToString();
    }
}
