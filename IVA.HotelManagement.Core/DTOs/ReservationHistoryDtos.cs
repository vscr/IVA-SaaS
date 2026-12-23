namespace IVA.HotelManagement.Core.DTOs;

/// <summary>05.10.2026 (Faz 6.3): rezervasyon detayındaki "Geçmiş" kartının bir olayı (aynı anda, aynı kişinin yaptıkları).</summary>
public class ReservationHistoryItemDto
{
    /// <summary>Yerel saat.</summary>
    public DateTime At { get; set; }

    /// <summary>Kim; geçmiş kaydından önceki oluşturmada boş.</summary>
    public string? Actor { get; set; }

    /// <summary>created / change / payment (simge ve renk için).</summary>
    public string Kind { get; set; } = "change";

    public List<string> Lines { get; set; } = new();
}
