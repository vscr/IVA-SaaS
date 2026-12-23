// IVA.HotelManagement.Web/Models/PaymentCheckoutSummaryViewModel.cs
using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Web.Models;

/// <summary>
/// Ödeme bağlantısının ilk adımı (Heritage CheckoutSummary): misafir çekilecek tutarı görür, sağlayıcı oturumu
/// yalnız "Ödemeye geç" ile açılır.
/// </summary>
public class PaymentCheckoutSummaryViewModel
{
    /// <summary>Hesap başarısızsa boş; yalnız <see cref="ErrorMessage"/> gösterilir.</summary>
    public PaymentQuoteDto? Quote { get; set; }
    public string? ErrorMessage { get; set; }
    /// <summary>Misafirin rezervasyon sayfası (geri dönüş bağlantısı).</summary>
    public string ConfirmationUrl { get; set; } = "/";
}
