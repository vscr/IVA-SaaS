namespace IVA.HotelManagement.Core.Models;

public class IyzicoSettings
{
    /// <summary>iyzico API Key</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>iyzico Secret Key</summary>
    public string SecretKey { get; set; } = string.Empty;

    /// <summary>API base URL (sandbox veya canlı)</summary>
    public string BaseUrl { get; set; } = "https://sandbox-api.iyzipay.com";

    /// <summary>Entegrasyon aktif mi?</summary>
    public bool IsEnabled { get; set; } = false;
}
