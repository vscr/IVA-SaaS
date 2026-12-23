using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.DTOs;

/// <summary>
/// Heritage kasa (Faz 6.2) — seçilen gün/aralıkta tahsilat defterine giren ve çıkan para, yönteme göre.
/// "Önceki kayıt" satırları (ve onların geri alınması) kasaya sayılmaz: o para defterden önce alınmıştı.
/// Giderler yönteme dağıtılmaz; ayrı satır olarak net hesaptan düşülür.
/// </summary>
public class CashReportDto
{
    public DateTime From { get; set; }
    public DateTime To { get; set; }
    public bool IsSingleDay => From == To;

    /// <summary>Yöntem başına özet; online kart ödemeleri elle girilen karttan ayrı satırdır.</summary>
    public List<CashMethodRowDto> Methods { get; set; } = new();

    /// <summary>Yeniden eskiye.</summary>
    public List<CashEntryRowDto> Entries { get; set; } = new();

    public decimal TotalIn => Methods.Sum(m => m.In);
    public decimal TotalOut => Methods.Sum(m => m.Out);
    public decimal Net => TotalIn + TotalOut;

    public decimal Expenses { get; set; }
    public int ExpenseCount { get; set; }
    public decimal NetAfterExpenses => Net - Expenses;
}

public class CashMethodRowDto
{
    public string Method { get; set; } = PaymentMethods.Cash;
    public string Name { get; set; } = string.Empty;
    public bool IsOnline { get; set; }

    /// <summary>Tahsilatlar (artı).</summary>
    public decimal In { get; set; }

    /// <summary>İade ve geri almalar (eksi).</summary>
    public decimal Out { get; set; }

    public decimal Net => In + Out;
}

public class CashEntryRowDto
{
    public int Id { get; set; }
    public DateTime Date { get; set; }

    /// <summary>Kaydın girildiği an (yerel saat).</summary>
    public DateTime EnteredAt { get; set; }

    public int ReservationId { get; set; }
    public string GuestName { get; set; } = string.Empty;
    public string RoomCode { get; set; } = string.Empty;
    public PaymentEntryKind Kind { get; set; }
    public string KindName { get; set; } = string.Empty;
    public string MethodName { get; set; } = string.Empty;
    public bool IsOnline { get; set; }
    public decimal Amount { get; set; }
    public string? Note { get; set; }
    public string? CreatedBy { get; set; }
}
