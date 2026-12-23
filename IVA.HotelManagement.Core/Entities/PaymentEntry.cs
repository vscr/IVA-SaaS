using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Entities;

/// <summary>
/// Heritage tahsilat defteri (tenant kapsamlı). Rezervasyona giren ve çıkan her para ayrı satırdır; satır silinmez,
/// yanlış girilen tahsilat eksi bir "geri al" satırıyla düzeltilir. <see cref="Reservation.PaidAmount"/> bu satırların
/// toplamıdır ve yalnız defteri yazan kod (PaymentLedger) tarafından değiştirilir. Tutar her zaman TL'dir.
/// </summary>
public class PaymentEntry : BaseEntity
{
    public int ReservationId { get; set; }
    public Reservation Reservation { get; set; } = null!;

    /// <summary>İşlem günü (yerel tarih, saat yok).</summary>
    public DateTime Date { get; set; }

    /// <summary>TL; tahsilat artı, iade ve geri al eksi.</summary>
    public decimal Amount { get; set; }

    public PaymentEntryKind Kind { get; set; }

    /// <summary>Ödeme yöntemi kodu (Heritage tanım listesi, <see cref="Enums.PaymentMethods"/>).</summary>
    public string Method { get; set; } = PaymentMethods.Cash;

    public string? Note { get; set; }
    public const int NoteMaxLength = 300;

    /// <summary>Kaydı giren kullanıcının adı; online ödemede "Online ödeme", sistem işinde "Sistem".</summary>
    public string? CreatedBy { get; set; }

    /// <summary>Online kart ödemesine bağlı satır (tahsilat ya da iade). Bu satırlar elle geri alınamaz.</summary>
    public int? PaymentId { get; set; }
    public Payment? Payment { get; set; }

    /// <summary>Geri al satırında: geri alınan satır.</summary>
    public int? ReversesEntryId { get; set; }
}
