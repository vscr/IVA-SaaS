using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.DTOs;

/// <summary>Heritage: rezervasyonun tahsilat defteri (detay sayfası ve "Tahsilat al" penceresi).</summary>
public class PaymentLedgerDto
{
    public int ReservationId { get; set; }
    public string GuestName { get; set; } = string.Empty;
    public decimal TotalPrice { get; set; }
    public decimal PaidAmount { get; set; }
    public decimal Remaining => Math.Max(0, TotalPrice - PaidAmount);

    /// <summary>Panelden tahsilat alınabilir mi (iptal değil, kalan var).</summary>
    public bool CanCollect { get; set; }

    /// <summary>Pencerede önceden seçili yöntem: rezervasyonun yöntemi.</summary>
    public string DefaultMethod { get; set; } = string.Empty;

    /// <summary>Pencerede seçilebilen yöntemler (Tanım Listeleri'nde aktif olanlar).</summary>
    public List<PaymentMethodOption> Methods { get; set; } = new();

    /// <summary>Yeniden eskiye.</summary>
    public List<PaymentEntryDto> Entries { get; set; } = new();
}

public record PaymentMethodOption(string Code, string Name);

public class PaymentEntryDto
{
    public int Id { get; set; }
    public DateTime Date { get; set; }
    public DateTime CreatedAt { get; set; }
    public decimal Amount { get; set; }
    public PaymentEntryKind Kind { get; set; }
    public string Method { get; set; } = string.Empty;
    public string MethodName { get; set; } = string.Empty;
    public string? Note { get; set; }
    public string? CreatedBy { get; set; }
    public bool IsOnline { get; set; }

    /// <summary>Bu satır geri alındı mı (geri al satırı var).</summary>
    public bool IsReversed { get; set; }

    /// <summary>Elle girilmiş, geri alınmamış tahsilat ya da önceki kayıt.</summary>
    public bool CanReverse { get; set; }

    /// <summary>Ekranda kısa tür adı.</summary>
    public string KindName => Kind switch
    {
        PaymentEntryKind.Collection => "Tahsilat",
        PaymentEntryKind.Refund => "İade",
        PaymentEntryKind.Reversal => "Geri alma",
        PaymentEntryKind.Opening => "Önceki kayıt",
        _ => Kind.ToString()
    };
}
