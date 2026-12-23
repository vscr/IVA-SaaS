extern alias WebHost;
using System.Security.Cryptography;
using System.Text;
using ImageMagick;
using Xunit;
using Qr = WebHost::IVA.HotelManagement.Web.Platform.PlatformAuthenticatorQr;

namespace IVA.HotelManagement.Tests;

public sealed class SyntheticAuthenticatorQrTests
{
    [Fact]
    public void KnownPatternAndDisplayScaleRegressionsDecodeTheExactEnrollmentPayload()
    {
        // Fixed synthetic inputs found by comparing 2,048 seeds at three widths. No real MFA keys.
        foreach (var sample in new[] { 0, 1, 119, 153, 249, 286, 425, 480, 568, 603, 613, 684, 729, 768, 801,
            889, 977, 1078, 1083, 1134, 1244, 1255, 1270, 1277, 1348, 1421, 1488, 1537, 1538,
            1591, 1623, 1650, 1680, 1686, 1749, 1801, 1863, 1923, 1966, 2033 })
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"IVA synthetic QR regression {sample}"));
            var secret = new string(bytes.Select(b => "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567"[b & 31]).ToArray());
            var png = Convert.FromBase64String(Qr.CreateDataUri("platform@example.test", secret).Split(',')[1]);
            var expected = $"otpauth://totp/IVA%20Platform:platform%40example.test?secret={secret}"
                + "&issuer=IVA%20Platform&algorithm=SHA1&digits=6&period=30";
            foreach (var width in new[] { 0, 240, 320 })
            {
                var decoded = Decode(png, width);
                Assert.True(decoded != null, $"Synthetic sample {sample}, width {width} must decode.");
                Assert.Equal(expected, decoded!.Text);
            }
        }
    }

    internal static ZXing.Result? Decode(byte[] png, int width)
    {
        using var image = new MagickImage(png);
        // Matches the enrollment image's existing image-rendering:pixelated CSS.
        if (width != 0) { image.FilterType = FilterType.Point; image.Resize((uint)width, (uint)width); }
        image.Depth = 8;
        image.ColorType = ColorType.TrueColor;
        var pixels = image.ToByteArray(MagickFormat.Rgb);
        Assert.Equal(checked((int)(image.Width * image.Height * 3)), pixels.Length);
        // Legal patterns can defeat ZXing's detector. PureBarcode is a second path for these
        // synthetic images; after fractional scaling it cannot replace the ordinary detector.
        // https://github.com/micjahn/ZXing.Net/issues/506. Neither path proves camera acceptance.
        var source = new ZXing.RGBLuminanceSource(pixels, (int)image.Width, (int)image.Height,
            ZXing.RGBLuminanceSource.BitmapFormat.RGB24);
        ZXing.Result? Read(bool pure) => new ZXing.BarcodeReaderGeneric
        {
            AutoRotate = true,
            Options = new ZXing.Common.DecodingOptions
            { PossibleFormats = [ZXing.BarcodeFormat.QR_CODE], TryHarder = true, TryInverted = true, PureBarcode = pure }
        }.Decode(source);
        return Read(false) ?? Read(true);
    }
}
