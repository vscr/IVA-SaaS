using System.ComponentModel.DataAnnotations;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;

namespace IVA.HotelManagement.Web.Models;

public sealed class PlatformCollectionForm
{
    public Guid OperationId { get; set; } = Guid.NewGuid();
    public long ExpectedSubscriptionRevision { get; set; }
    [Required(ErrorMessage = "Tahsilat günü zorunludur.")]
    public DateOnly? OccurredOn { get; set; }
    public string Amount { get; set; } = "";
    public string Currency { get; set; } = "TRY";
    public PlatformCollectionMethod Method { get; set; } = PlatformCollectionMethod.BankTransfer;
    [Required(ErrorMessage = "Açıklama zorunludur."), StringLength(500)]
    public string Note { get; set; } = "";
}
public sealed class PlatformReversalForm
{
    public Guid OperationId { get; set; }
    public Guid EntryId { get; set; }
    [Required(ErrorMessage = "Geri alma nedeni zorunludur."), StringLength(500)]
    public string Reason { get; set; } = "";
}
public sealed class PlatformBillingViewModel
{
    public Guid HotelId { get; init; }
    public string HotelName { get; init; } = "";
    public string TimeZoneId { get; init; } = "";
    public TenantSubscription? Subscription { get; init; }
    /// <summary>Otelin saat dilimine göre bugün (ileri tarihli tahsilat sınırı).</summary>
    public DateOnly Today { get; init; }
    public PlatformCollectionForm Form { get; init; } = new();
    /// <summary>Kaydedilemeyen geri alma: o satırın formu açık ve yazılan nedenle gelir.</summary>
    public PlatformReversalForm? Reversal { get; init; }
    public PlatformBillingStatement Statement { get; init; } = null!;
}
