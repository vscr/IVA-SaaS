namespace IVA.HotelManagement.Web.Infrastructure;

public static class UploadLimits
{
    // Decimal request limit leaves room below Cloudflare's 100 MB edge limit, including multipart overhead.
    public const long MaximumRequestBytes = 90_000_000;
    public const long MaximumBatchBytes = 80 * 1024 * 1024;
    public const string BatchTooLargeMessage =
        "Seçilen dosyaların toplamı 80 MB sınırını aşıyor. Daha az dosya seçerek ayrı gruplar halinde yükleyin. Fotoğraf başına sınır 10 MB, video başına 80 MB.";

    // Tek görsellik formlar (logo, favicon, tesis fotoğrafı): 10 MB dosya + multipart payı. İstek sınırı dosya
    // sınırına eşitken 10 MB'a yakın dosya mesajsız 413 sayfasına düşüyordu.
    public const long SingleImageRequestBytes = 12_000_000;
    public const string SingleImageTooLargeMessage = "Dosya 10 MB sınırını aşıyor. JPG, PNG veya WEBP; en fazla 10 MB.";

    public static bool IsBatchTooLarge(IEnumerable<IFormFile>? files)
    {
        long remaining = MaximumBatchBytes;
        foreach (var file in files ?? [])
        {
            if (file.Length < 0 || file.Length > remaining) return true;
            remaining -= file.Length;
        }
        return false;
    }
}
