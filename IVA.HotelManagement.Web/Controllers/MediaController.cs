using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;
using IVA.HotelManagement.Web.Infrastructure;

namespace IVA.HotelManagement.Web.Controllers;

[ApiController]
[Route("media")]
public sealed class MediaController : ControllerBase
{
    private static readonly HashSet<(int Width, int? Height)> AllowedSizes =
    [
        (240, 180), (480, 320), (480, 360), (480, 600), (720, 900), (768, 700),
        (960, 720), (960, 1200), (1600, 700), (640, 480), (640, 600), (720, 440),
        (768, 900), (960, 600), (960, 640), (960, 800), (1280, 720),
        (1280, 900), (1600, 900), (1600, 1000), (1920, 1200),
        (768, null), (1280, null), (2048, null)
    ];

    private readonly ImageVariantService _variants;
    private readonly ITenantContext _tenant;
    private readonly bool _multiTenant;

    public MediaController(ImageVariantService variants, ITenantContext tenant, IConfiguration configuration)
    {
        _variants = variants;
        _tenant = tenant;
        _multiTenant = configuration.GetValue("Tenancy:EnableMultiTenantHosting", false);
    }

    [HttpGet("image")]
    public async Task<IActionResult> Image([FromQuery] string path, [FromQuery] int width,
        [FromQuery] int? height, CancellationToken cancellationToken)
    {
        if (!_tenant.IsResolved) return NotFound();
        if (path.Length > 512 || !AllowedSizes.Contains((width, height))) return BadRequest();
        var variant = await _variants.GetOrCreateAsync(
            path, _tenant.Tenant.Id, _multiTenant, width, height, cancellationToken);
        if (variant is null) return NotFound();
        FileStream stream;
        DateTime modified;
        try
        {
            modified = System.IO.File.GetLastWriteTimeUtc(variant.PhysicalPath);
            // An in-flight response may finish while its source/derivatives are deleted.
            stream = new FileStream(variant.PhysicalPath, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 81920, useAsync: true);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return NotFound();
        }
        Response.Headers.CacheControl = "public,max-age=31536000,immutable";
        PublicAssetCache.Mark(HttpContext, immutable: true);
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return new FileStreamResult(stream, variant.ContentType) { EnableRangeProcessing = true, LastModified = modified };
    }
}
