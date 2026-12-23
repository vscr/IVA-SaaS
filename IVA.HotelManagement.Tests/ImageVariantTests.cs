using ImageMagick;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Services;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class ImageVariantTests
{
    [Fact]
    public async Task DeletionCompetesWithRenderingWithoutRecreatingVariantsOrRemovingOtherSources()
    {
        var root = Path.Combine(Path.GetTempPath(), "iva-image-variant-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var tenant = Guid.NewGuid();
            var other = Guid.NewGuid();
            var uploader = new FileUploadService(root, new MediaTenant(tenant), uploadsRootPath: root);
            var otherUploader = new FileUploadService(root, new MediaTenant(other), uploadsRootPath: root);
            using var png = new MagickImage(MagickColors.Blue, 800, 600);
            var bytes = png.ToByteArray(MagickFormat.Png);
            var own = await uploader.UploadImageAsync(new MemoryStream(bytes), "same.png", "rooms");
            var foreign = await otherUploader.UploadImageAsync(new MemoryStream(bytes), "same.png", "rooms");
            var variants = new ImageVariantService(root);
            var retained = (await variants.GetOrCreateAsync(foreign.FilePath, other, true, 240, 180))!;
            var retainedBytes = await File.ReadAllBytesAsync(retained.PhysicalPath);
            Assert.NotNull(await variants.GetOrCreateAsync(own.FilePath, tenant, true, 240, 180));
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                variants.GetOrCreateAsync(own.FilePath, tenant, true, 480, 320, cancelled.Token));
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var renders = Enumerable.Range(0, 12).Select(i => Task.Run(async () =>
            {
                await start.Task;
                return await new ImageVariantService(root).GetOrCreateAsync(own.FilePath, tenant, true, 320 + i * 8, 240);
            })).ToArray();
            var deletion = Task.Run(async () => { await start.Task; return uploader.DeleteImage(own.FilePath); });
            start.SetResult();
            await Task.WhenAll(renders);
            Assert.True(await deletion);
            Assert.Null(await variants.GetOrCreateAsync(own.FilePath, tenant, true, 240, 180));
            Assert.Equal(retained.PhysicalPath, Assert.Single(Directory.GetFiles(Path.Combine(root, ".variants"), "*.webp", SearchOption.AllDirectories)));
            Assert.Empty(Directory.GetFiles(Path.Combine(root, ".variants"), "*.tmp", SearchOption.AllDirectories));
            Assert.Equal(retainedBytes, await File.ReadAllBytesAsync(retained.PhysicalPath));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(root, foreign.FilePath["/uploads/".Length..].Replace('/', Path.DirectorySeparatorChar))));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    private sealed record MediaTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "synthetic", "Synthetic");
        public TenantRole? Role => null;
        public string? UserId => null;
    }

    [Fact]
    public async Task CreatesCroppedWebpAndCachesOnlyForOwningTenant()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "iva-image-variant-" + Guid.NewGuid().ToString("N")));
        var tenant = Guid.NewGuid();
        var other = Guid.NewGuid();
        var relative = $"/uploads/tenants/{tenant:N}/rooms/photo.png";
        var folder = Path.Combine(root, "tenants", tenant.ToString("N"), "rooms");
        Directory.CreateDirectory(folder);
        using (var source = new MagickImage(MagickColors.Blue, 400, 300))
            source.Write(Path.Combine(folder, "photo.png"), MagickFormat.Png);
        try
        {
            var service = new ImageVariantService(root);
            var result = await service.GetOrCreateAsync(relative, tenant, true, 240, 180);
            Assert.NotNull(result);
            Assert.Equal("image/webp", result.ContentType);
            using (var image = new MagickImage(result.PhysicalPath))
            {
                Assert.Equal((uint)240, image.Width);
                Assert.Equal((uint)180, image.Height);
                Assert.Equal(MagickFormat.WebP, image.Format);
            }
            Assert.Equal(result.PhysicalPath,
                (await service.GetOrCreateAsync(relative, tenant, true, 240, 180))!.PhysicalPath);
            var widthOnly = await service.GetOrCreateAsync(relative, tenant, true, 768, null);
            Assert.NotNull(widthOnly);
            using (var hero = new MagickImage(widthOnly.PhysicalPath))
            {
                Assert.Equal((uint)400, hero.Width);
                Assert.Equal((uint)300, hero.Height);
            }
            Assert.Null(await service.GetOrCreateAsync(relative, other, true, 240, 180));
            Assert.Null(await service.GetOrCreateAsync(
                $"/uploads/tenants/{tenant:N}/../rooms/photo.png", tenant, true, 240, 180));
            Assert.Null(await service.GetOrCreateAsync(
                $"/uploads/tenants/{tenant:N}/%2e%2e/rooms/photo.png", tenant, true, 240, 180));
            using (var legacy = new MagickImage(MagickColors.Red, 400, 300))
                legacy.Write(Path.Combine(folder, "legacy.jpg"), MagickFormat.WebP);
            Assert.NotNull(await service.GetOrCreateAsync(
                $"/uploads/tenants/{tenant:N}/rooms/legacy.jpg", tenant, true, 240, 180));
            using (var legacyAvif = new MagickImage(MagickColors.Green, 400, 300))
                legacyAvif.Write(Path.Combine(folder, "legacy-avif.jpg"), MagickFormat.Avif);
            Assert.NotNull(await service.GetOrCreateAsync(
                $"/uploads/tenants/{tenant:N}/rooms/legacy-avif.jpg", tenant, true, 240, 180));
            await File.WriteAllTextAsync(Path.Combine(folder, "invalid.jpg"), "%PDF-1.7 fake image content");
            Assert.Null(await service.GetOrCreateAsync(
                $"/uploads/tenants/{tenant:N}/rooms/invalid.jpg", tenant, true, 240, 180));
        }
        finally
        {
            // Only the unique temporary directory created by this test is removed.
            if (Path.GetFileName(root).StartsWith("iva-image-variant-", StringComparison.Ordinal) && Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
