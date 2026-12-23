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

// Defne Villa (06.11.2026): platformdan yeni otel açılırken sahip e-postası mevcut bir hesaba aitse hesap uyarısız
// bağlanıyor ve formdaki şifre sessizce yok sayılıyordu. Artık bağlama açık onay ister, dolu şifre reddedilir ve
// sonuç mesajı hesabın diğer otellerini söyler.
public sealed class PlatformOwnerLinkTests
{
    private const string ExistingEmail = "prova-owner@example.test";
    private const string ExistingPassword = "Original123!";

    [Fact]
    public async Task New_email_creates_a_new_owner_account_as_before()
    {
        await using var h = await Harness.CreateAsync();
        var result = await h.Controller.Create("defne-villa", "Defne Villa", "new-owner@example.test", "Fresh123!", "Yeni Sahip",
            linkExisting: false, confirmedEmail: null, kind: "live", CancellationToken.None);

        // 22.11.2026: the next step is the address, so the detail page opens at that section.
        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(PlatformController.Detail), redirect.ActionName);
        Assert.Equal(PlatformController.NewHotelNextSection, redirect.Fragment);
        Assert.Equal("adres", redirect.Fragment);
        var user = await h.Users.FindByEmailAsync("new-owner@example.test");
        Assert.NotNull(user);
        Assert.True(await h.Users.CheckPasswordAsync(user!, "Fresh123!"));
        Assert.Equal("Yeni Sahip", user!.FullName);
        Assert.Contains("yeni bir otel sahibi hesabı açıldı", (string)h.Controller.TempData["PlatformMessage"]!);
    }

    [Fact]
    public async Task Existing_email_without_confirmation_creates_nothing_and_returns_the_filled_form()
    {
        await using var h = await Harness.CreateAsync();
        var result = await h.Controller.Create("defne-villa", "Defne Villa", ExistingEmail, "", "Başka Ad",
            linkExisting: false, confirmedEmail: null, kind: "live", CancellationToken.None);

        // Post/Redirect/Get (22.11.2026): the refusal returns to GET /Platform/New, which draws the same filled form.
        Assert.Equal("/Platform/New", Assert.IsType<RedirectResult>(result).Url);
        var view = Assert.IsType<ViewResult>(h.Controller.New());
        Assert.Equal("~/Views/Platform/New.cshtml", view.ViewName);
        var existing = Assert.IsType<ExistingOwnerAccountException>((object?)h.Controller.ViewBag.ExistingAccount);
        Assert.False(existing.PasswordProvided);
        var hotel = Assert.Single(existing.OtherHotels);
        Assert.Equal("Prova Otel", hotel.Name);
        Assert.Equal(TenantRole.Owner, hotel.Role);
        Assert.Equal("defne-villa", (string)h.Controller.ViewBag.Slug);
        Assert.Equal("Defne Villa", (string)h.Controller.ViewBag.Name);
        Assert.Equal(ExistingEmail, (string)h.Controller.ViewBag.OwnerEmail);
        Assert.False(await h.Db.Tenants.AnyAsync(t => t.Slug == "defne-villa"));
        Assert.Equal(1, await h.Db.TenantMemberships.CountAsync());
    }

    [Fact]
    public async Task Existing_email_with_confirmation_links_without_changing_the_account_and_names_other_hotels()
    {
        await using var h = await Harness.CreateAsync();
        var before = (await h.Users.FindByEmailAsync(ExistingEmail))!;
        var (hash, stamp) = (before.PasswordHash, before.SecurityStamp);

        var result = await h.Controller.Create("defne-villa", "Defne Villa", ExistingEmail, null, null,
            linkExisting: true, confirmedEmail: ExistingEmail.ToUpperInvariant(), kind: "live", CancellationToken.None);

        Assert.IsType<RedirectToActionResult>(result);
        var tenant = await h.Db.Tenants.SingleAsync(t => t.Slug == "defne-villa");
        var owner = await h.Db.TenantMemberships.SingleAsync(m => m.TenantId == tenant.Id);
        Assert.Equal(before.Id, owner.UserId);
        Assert.Equal(TenantRole.Owner, owner.Role);

        var after = (await h.Users.FindByEmailAsync(ExistingEmail))!;
        Assert.Equal(hash, after.PasswordHash);
        Assert.Equal(stamp, after.SecurityStamp);
        Assert.Equal("Prova Sahibi", after.FullName);
        Assert.True(await h.Users.CheckPasswordAsync(after, ExistingPassword));

        var message = (string)h.Controller.TempData["PlatformMessage"]!;
        Assert.Contains("mevcut şifresi geçerli", message);
        Assert.Contains("başka otellerde de yetkili: Prova Otel (Sahip)", message);
    }

    [Fact]
    public async Task Existing_email_with_a_typed_password_is_refused_with_a_clear_warning_even_when_confirmed()
    {
        await using var h = await Harness.CreateAsync();
        var hash = (await h.Users.FindByEmailAsync(ExistingEmail))!.PasswordHash;

        var result = await h.Controller.Create("defne-villa", "Defne Villa", ExistingEmail, "NewPass123!", null,
            linkExisting: true, confirmedEmail: ExistingEmail, kind: "live", CancellationToken.None);

        Assert.Equal("/Platform/New", Assert.IsType<RedirectResult>(result).Url);
        // The typed password never travels with the kept form values.
        Assert.DoesNotContain("NewPass123!", (string)h.Controller.TempData[PlatformController.NewHotelDraftKey]!);
        Assert.IsType<ViewResult>(h.Controller.New());
        var existing = Assert.IsType<ExistingOwnerAccountException>((object?)h.Controller.ViewBag.ExistingAccount);
        Assert.True(existing.PasswordProvided);
        Assert.Contains("yazdığınız şifre kullanılmaz", (string)h.Controller.ViewBag.Error);
        Assert.False(await h.Db.Tenants.AnyAsync(t => t.Slug == "defne-villa"));
        Assert.Equal(hash, (await h.Users.FindByEmailAsync(ExistingEmail))!.PasswordHash);
    }

    [Fact]
    public async Task Confirmation_given_for_another_email_does_not_count()
    {
        await using var h = await Harness.CreateAsync();
        var result = await h.Controller.Create("defne-villa", "Defne Villa", ExistingEmail, "", null,
            linkExisting: true, confirmedEmail: "someone-else@example.test", kind: "live", CancellationToken.None);

        Assert.IsType<RedirectResult>(result);
        Assert.IsType<ViewResult>(h.Controller.New());
        Assert.IsType<ExistingOwnerAccountException>((object?)h.Controller.ViewBag.ExistingAccount);
        Assert.False(await h.Db.Tenants.AnyAsync(t => t.Slug == "defne-villa"));
    }

    [Fact]
    public async Task Refused_create_keeps_values_once_and_a_plain_new_page_is_empty()
    {
        await using var h = await Harness.CreateAsync();
        var result = await h.Controller.Create("prova", "Kötü Ad", "owner@example.test", "Fresh123!", "Ad Soyad",
            linkExisting: false, confirmedEmail: null, kind: "demo", CancellationToken.None);

        Assert.Equal("/Platform/New", Assert.IsType<RedirectResult>(result).Url);
        Assert.DoesNotContain("Fresh123!", (string)h.Controller.TempData[PlatformController.NewHotelDraftKey]!);
        Assert.IsType<ViewResult>(h.Controller.New());
        Assert.False(string.IsNullOrWhiteSpace((string?)h.Controller.ViewBag.Error));
        Assert.Equal("prova", (string)h.Controller.ViewBag.Slug);
        Assert.Contains("zaten kayıtlı", (string)h.Controller.ViewBag.Error);
        Assert.Equal("Kötü Ad", (string)h.Controller.ViewBag.Name);
        Assert.Equal("owner@example.test", (string)h.Controller.ViewBag.OwnerEmail);
        Assert.Equal("Ad Soyad", (string)h.Controller.ViewBag.OwnerFullName);
        Assert.Equal(TenantKind.Demo, (TenantKind?)h.Controller.ViewBag.Kind);
        Assert.Null((object?)h.Controller.ViewBag.ExistingAccount);

        // The draft is consumed: once the GET request ends (TempData saved), the next plain visit starts empty.
        h.Controller.TempData.Save();
        var fresh = new PlatformController(null!, null!, null!)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
            TempData = h.Controller.TempData
        };
        Assert.IsType<ViewResult>(fresh.New());
        Assert.Null((object?)fresh.ViewBag.Slug);
        Assert.Null((object?)fresh.ViewBag.Error);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly ServiceProvider root;
        private readonly AsyncServiceScope scope;
        public ApplicationDbContext Db { get; }
        public UserManager<ApplicationUser> Users { get; }
        public PlatformController Controller { get; }

        private Harness(ServiceProvider root)
        {
            this.root = root;
            scope = root.CreateAsyncScope();
            Db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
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

            // Prova: an existing hotel whose Owner is the account that will be typed into the new-hotel form.
            var user = new ApplicationUser { UserName = ExistingEmail, Email = ExistingEmail, FullName = "Prova Sahibi", EmailConfirmed = true };
            Assert.True((await h.Users.CreateAsync(user, ExistingPassword)).Succeeded);
            var catalog = h.scope.ServiceProvider.GetRequiredService<TenantCatalogService>();
            var prova = await catalog.CreateAsync("prova", "Prova Otel");
            await catalog.AddMembershipAsync(prova.Id, ExistingEmail, TenantRole.Owner);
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
