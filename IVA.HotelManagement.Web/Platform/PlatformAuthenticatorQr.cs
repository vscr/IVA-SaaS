using QRCoder;

namespace IVA.HotelManagement.Web.Platform;

public static class PlatformAuthenticatorQr
{
    private const string Issuer = "IVA Platform";

    // The secret stays in the no-store enrollment response, never in an image request URL or file.
    // PngByteQRCode uses managed rendering on both Windows and Linux.
    public static string CreateDataUri(string account, string secret)
    {
        var issuer = Uri.EscapeDataString(Issuer);
        var uri = $"otpauth://totp/{issuer}:{Uri.EscapeDataString(account)}"
            + $"?secret={Uri.EscapeDataString(secret)}&issuer={issuer}&algorithm=SHA1&digits=6&period=30";
        using var data = QRCodeGenerator.GenerateQrCode(uri, QRCodeGenerator.ECCLevel.Q);
        using var png = new PngByteQRCode(data);
        return "data:image/png;base64," + Convert.ToBase64String(png.GetGraphic(6));
    }
}
