using System.ComponentModel.DataAnnotations;
using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Entities;

/// <summary>
/// Kalıcı bildirim kuyruğu. Üretici, bildirimi domain değişikliğiyle aynı transaction'da buraya yazar;
/// teslim worker'ı due kayıtları alıp gönderir, hatada üstel backoff ile yeniden dener. BaseEntity
/// üzerinden ITenantOwned'dır; TenantId ve tenant sorgu filtresi otomatik uygulanır.
/// </summary>
public class NotificationOutbox : BaseEntity
{
    public NotificationOutboxKind Kind { get; set; }
    public NotificationOutboxStatus Status { get; set; } = NotificationOutboxStatus.Pending;

    /// <summary>Aynı bildirimin iki kez kuyruğa alınmasını engeller ((TenantId, IdempotencyKey) benzersiz).</summary>
    [Required, MaxLength(200)]
    public string IdempotencyKey { get; set; } = string.Empty;

    public string? PayloadJson { get; set; }

    public int AttemptCount { get; set; }
    public DateTime AvailableAt { get; set; } = DateTime.UtcNow;
    public DateTime? ProcessingStartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }

    [MaxLength(2000)]
    public string? LastError { get; set; }
}
