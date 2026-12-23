using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Platform otel detayı (13.11.2026): bölüm kaydından sonra sayfa en üste atlıyordu. Kayıt artık kendi bölümüne döner
// (#bölüm; JavaScript kapalıyken de). Sonuç mesajı yalnız kısa bildirimdir (toast, 13.11.2026); bölüm işareti TempData'ya yazılmaz. Sayfa geneli
// değişen etkinleştirme/askıya alma sayfanın başına döner.
public sealed class PlatformSectionRedirectTests
{
    private const string OwnerEmail = "bolum-sahibi@example.test";

    [Fact]
    public async Task General_save_returns_to_its_section_with_the_message_marked_for_it()
    {
        await using var h = await Harness.CreateAsync();
        var result = await h.Controller.SaveGeneral(h.TenantId, "Yeni Ad", "Europe/Istanbul", CancellationToken.None);

        AssertSection(h, result, PlatformController.SectionGeneral);
        Assert.Equal("Genel bilgiler güncellendi.", h.Controller.TempData["PlatformMessage"]);
    }

    [Fact]
    public async Task Address_save_and_manual_verification_return_to_the_address_section()
    {
        await using var h = await Harness.CreateAsync();
        AssertSection(h, await h.Controller.ChangeAddress(h.TenantId, "bolum-otel.example.test", CancellationToken.None), PlatformController.SectionAddress);

        var domain = await h.Db.TenantDomains.AsNoTracking().SingleAsync(d => d.TenantId == h.TenantId);
        h.Controller.TempData.Clear();
        AssertSection(h, await h.Controller.VerifyDomain(h.TenantId, domain.Id, CancellationToken.None), PlatformController.SectionAddress);
        Assert.Equal("Adres doğrulandı olarak işaretlendi.", h.Controller.TempData["PlatformMessage"]);
    }

    [Fact]
    public async Task A_refused_verification_still_returns_to_the_address_section_with_the_error()
    {
        await using var h = await Harness.CreateAsync();
        var result = await h.Controller.VerifyDomain(h.TenantId, Guid.NewGuid(), CancellationToken.None);

        AssertSection(h, result, PlatformController.SectionAddress);
        Assert.Contains("Adres bulunamadı", (string)h.Controller.TempData["PlatformError"]!);
    }

    [Fact]
    public async Task Owner_and_kind_saves_return_to_their_sections()
    {
        await using var h = await Harness.CreateAsync();
        AssertSection(h, await h.Controller.ChangeOwner(h.TenantId, OwnerEmail, CancellationToken.None), PlatformController.SectionOwner);

        h.Controller.TempData.Clear();
        AssertSection(h, await h.Controller.ChangeKind(h.TenantId, "demo", true, "bolum-otel", CancellationToken.None), PlatformController.SectionKind);
        Assert.Equal(TenantKind.Demo, (await h.Db.Tenants.AsNoTracking().SingleAsync(t => t.Id == h.TenantId)).Kind);
    }

    [Fact]
    public async Task Activation_is_page_wide_and_returns_to_the_top_without_a_section_mark()
    {
        await using var h = await Harness.CreateAsync();
        var result = Assert.IsType<RedirectToActionResult>(await h.Controller.SetActive(h.TenantId, true, CancellationToken.None));

        Assert.Equal(nameof(PlatformController.Detail), result.ActionName);
        Assert.Null(result.Fragment);
        Assert.False(h.Controller.TempData.ContainsKey("PlatformSection"));
        // No verified address yet: the refusal is shown as an error toast.
        Assert.Contains("doğrulanmış bir adres", (string)h.Controller.TempData["PlatformError"]!);
    }

    private static void AssertSection(Harness h, IActionResult result, string section)
    {
        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(PlatformController.Detail), redirect.ActionName);
        Assert.Null(redirect.ControllerName);
        Assert.Equal(h.TenantId, redirect.RouteValues!["id"]);
        Assert.Equal(section, redirect.Fragment);
        Assert.False(h.Controller.TempData.ContainsKey("PlatformSection"));
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly ServiceProvider root;
        private readonly AsyncServiceScope scope;
        public ApplicationDbContext Db { get; }
        public PlatformController Controller { get; }
        public Guid TenantId { get; private set; }

        private Harness(ServiceProvider root)
        {
            this.root = root;
            scope = root.CreateAsyncScope();
            Db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var http = new DefaultHttpContext();
            Controller = new PlatformController(scope.ServiceProvider.GetRequiredService<TenantCatalogService>(),
                scope.ServiceProvider.GetRequiredService<TenantOnboardingService>(), null!)
            {
                ControllerContext = new ControllerContext { HttpContext = http },
                TempData = new TempDataDictionary(http, new NoTempData())
            };
        }

        public static async Task<Harness> CreateAsync()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDataProtection();
            var name = Guid.NewGuid().ToString();
            services.AddDbContext<ApplicationDbContext>(o => o.UseInMemoryDatabase(name)
                .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
            services.AddIdentityCore<ApplicationUser>().AddEntityFrameworkStores<ApplicationDbContext>().AddDefaultTokenProviders();
            services.AddScoped<TenantCatalogService>();
            services.AddScoped<TenantOnboardingService>();
            var h = new Harness(services.BuildServiceProvider());

            var users = h.scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.True((await users.CreateAsync(new ApplicationUser { UserName = OwnerEmail, Email = OwnerEmail, EmailConfirmed = true }, "Original123!")).Succeeded);
            var tenant = await h.scope.ServiceProvider.GetRequiredService<TenantCatalogService>().CreateAsync("bolum-otel", "Bölüm Otel");
            h.TenantId = tenant.Id;
            h.Db.ChangeTracker.Clear();
            return h;
        }

        public async ValueTask DisposeAsync()
        {
            await scope.DisposeAsync();
            await root.DisposeAsync();
        }
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
