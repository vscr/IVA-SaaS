using System.ComponentModel.DataAnnotations;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;

namespace IVA.HotelManagement.Web.Models;

public sealed class PlatformSubscriptionForm
{
    [Required(ErrorMessage = "Dönem başlangıcı zorunludur.")]
    public DateOnly? PeriodStart { get; set; }
    [Required(ErrorMessage = "Dönem sonu zorunludur.")]
    public DateOnly? PeriodEnd { get; set; }
    public string Fee { get; set; } = "";
    public SubscriptionState State { get; set; } = SubscriptionState.Active;
    public long ExpectedRevision { get; set; }
    [Required(ErrorMessage = "Değişiklik nedeni zorunludur."), StringLength(500)]
    public string Reason { get; set; } = "";
}

public sealed class PlatformSubscriptionViewModel
{
    public Guid TenantId { get; init; }
    public string TenantName { get; init; } = "";
    public string TimeZoneId { get; init; } = "";
    public SubscriptionStatus Status { get; init; } = SubscriptionPolicy.Evaluate(null, default);
    public TenantSubscription? Current { get; init; }
    public DateOnly Today { get; init; }
    public PlatformSubscriptionForm Form { get; init; } = new();
    public List<TenantSubscriptionChange> History { get; init; } = [];
}
