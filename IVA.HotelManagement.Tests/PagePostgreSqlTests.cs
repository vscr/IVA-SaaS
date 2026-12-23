using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Heritage CMS sayfaları her otelde ortak kodla çalışır; adres, içerik ve görseller otele aittir.
public sealed class PagePostgreSqlTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PagesAreTenantScopedAndImagesCannotCrossHotels()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using var hotelA = Db(options, a);
        try
        {
            await hotelA.Database.MigrateAsync();
            hotelA.Tenants.AddRange(new Tenant { Id = a, Slug = "hotel-a", Name = "A" },
                new Tenant { Id = b, Slug = "hotel-b", Name = "B" });
            hotelA.Languages.AddRange(
                new Language { Code = "tr", Name = "Türkçe", NativeName = "Türkçe", IsDefault = true, IsActive = true },
                new Language { Code = "en", Name = "English", NativeName = "English", IsActive = true });
            await hotelA.SaveChangesAsync();

            var serviceA = new PageService(hotelA);
            var createdA = await serviceA.CreateAsync(new PageEditDto
            {
                Title = "Hakkımızda", Content = "**A** oteli", IsPublished = true, ShowInMenu = true,
                PageType = PageType.Gallery, CoverImagePath = "javascript:alert(1)",
                Translations = [new PageTranslationDto { LanguageCode = "en", Title = "About A", Content = "Hotel A" }]
            });
            Assert.True(createdA.Success, createdA.ErrorMessage);
            var imageA = await serviceA.AddImageAsync(createdA.PageId, "/uploads/tenants/a/pages/1.webp", "A");

            Assert.Null((await serviceA.GetForEditAsync(createdA.PageId))!.CoverImagePath);
            Assert.False((await serviceA.CreateAsync(new PageEditDto { Title = "Hakkımızda" })).Success);
            Assert.False((await serviceA.CreateAsync(new PageEditDto { Title = "Admin", Slug = "admin" })).Success);
            Assert.Equal("About A", (await serviceA.GetBySlugAsync("hakkimizda", "en"))!.Title);

            await using var hotelB = Db(options, b);
            var serviceB = new PageService(hotelB);
            Assert.Null(await serviceB.GetBySlugAsync("hakkimizda", "tr"));
            Assert.Empty(await serviceB.GetAllAsync());
            Assert.Empty(await serviceB.GetNavigationPagesAsync("tr"));
            Assert.Null(await serviceB.GetForEditAsync(createdA.PageId));

            // Aynı adres başka otelde serbest; misafir her otelde kendi sayfasını görür.
            var createdB = await serviceB.CreateAsync(new PageEditDto { Title = "Hakkımızda", Content = "B oteli", IsPublished = true });
            Assert.True(createdB.Success, createdB.ErrorMessage);
            var pageB = (await serviceB.GetBySlugAsync("hakkimizda", "en"))!;
            Assert.Equal("Hakkımızda", pageB.Title);
            Assert.Equal("tr", pageB.FallbackLanguageCode);

            // B, A'nın sayfasına görsel ekleyemez, A'nın görselini silemez/değiştiremez.
            await Assert.ThrowsAsync<InvalidOperationException>(() => serviceB.AddImageAsync(createdA.PageId, "/uploads/x.webp", null));
            Assert.Null(await serviceB.DeleteImageAsync(createdA.PageId, imageA));
            await serviceB.UpdateImageTextAsync(createdA.PageId, imageA, "hijack", "hijack", GalleryCategory.Hotel);
            await serviceB.UpdateImageOrderAsync(createdA.PageId, [imageA]);
            Assert.False(await serviceB.DeleteAsync(createdA.PageId));
            await using (var forged = Db(options, b))
            {
                forged.PageImages.Add(new PageImage { PageId = createdA.PageId, FilePath = "/uploads/forged.webp" });
                await Assert.ThrowsAsync<DbUpdateException>(() => forged.SaveChangesAsync());
            }

            hotelA.ChangeTracker.Clear();
            var imageRow = await hotelA.PageImages.SingleAsync();
            Assert.Equal("A", imageRow.AltText);
            Assert.Equal(GalleryCategory.None, imageRow.Category);

            // Görsel yalnız kendi sayfasının kimliğiyle silinir; sayfa silinince çeviriler de gider.
            Assert.Null(await serviceA.DeleteImageAsync(createdB.PageId, imageA));
            Assert.Equal("/uploads/tenants/a/pages/1.webp", await serviceA.DeleteImageAsync(createdA.PageId, imageA));
            Assert.True(await serviceA.DeleteAsync(createdA.PageId));
            hotelA.ChangeTracker.Clear();
            Assert.Empty(await hotelA.PageTranslations.ToListAsync());
            Assert.Single(await serviceB.GetAllAsync());
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException("Invalid test database target.");
            await hotelA.Database.EnsureDeletedAsync();
        }
    }

    private static ApplicationDbContext Db(DbContextOptions<ApplicationDbContext> options, Guid id) => new(options, new TestTenant(id));

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}
