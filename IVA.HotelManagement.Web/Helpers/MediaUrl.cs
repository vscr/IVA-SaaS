namespace IVA.HotelManagement.Web.Helpers;

/// <summary>
/// Heritage görünümlerinin oda ve galeri görselleri için boyutlandırılmış adresleri.
/// </summary>
public static class MediaUrl
{
    public static string Image(string? sourcePath, int width, int? height = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) ||
            !sourcePath.StartsWith("/uploads/", StringComparison.OrdinalIgnoreCase))
            return sourcePath ?? string.Empty;

        var url = $"/media/image?path={Uri.EscapeDataString(sourcePath)}&width={width}";
        return height.HasValue ? $"{url}&height={height.Value}" : url;
    }
}
