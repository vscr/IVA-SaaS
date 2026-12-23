namespace IVA.HotelManagement.Web.Models;

public class ErrorViewModel
{
    public string? RequestId { get; set; }

    /// <summary>Durum kodu (404 vb.); istisna sayfasında null.</summary>
    public int? StatusCode { get; set; }

    public bool IsNotFound => StatusCode == 404;

    public bool ShowRequestId => !string.IsNullOrEmpty(RequestId);
}
