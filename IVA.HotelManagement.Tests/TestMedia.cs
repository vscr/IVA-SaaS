using ImageMagick;

namespace IVA.HotelManagement.Tests;

/// <summary>Yükleme servisi içeriği doğruladığından testler gerçek bir görsel göndermelidir.</summary>
internal static class TestMedia
{
    public static byte[] Avif()
    {
        using var image = new MagickImage(MagickColors.SteelBlue, 16, 12);
        return image.ToByteArray(MagickFormat.Avif);
    }

    public static byte[] Jpeg()
    {
        using var image = new MagickImage(MagickColors.White, 1, 1);
        return image.ToByteArray(MagickFormat.Jpeg);
    }
}
