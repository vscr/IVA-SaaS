namespace IVA.HotelManagement.Web.Models;

/// <summary>JS'siz gönderimde hata olursa iletişim formunun yeniden doldurulması için (TempData).</summary>
public sealed record ContactFormEcho(string? Name, string? Email, string? Phone, string? Message, bool AcceptPrivacy);
