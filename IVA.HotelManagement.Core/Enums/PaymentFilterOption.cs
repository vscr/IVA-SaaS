namespace IVA.HotelManagement.Core.Enums;

/// <summary>Admin/ReservationManagement filtre ekranında "Ödeme Durumu" seçimi için (06.07.2026 eklendi).</summary>
public enum PaymentFilterOption
{
    Incomplete = 1,   // Tamamlanmamış (Kısmi + Hiç Ödenmemiş) — PaidAmount < TotalPrice
    Unpaid = 2,       // Hiç Ödenmemiş — PaidAmount == 0
    Partial = 3,      // Kısmi Ödenmiş — 0 < PaidAmount < TotalPrice
    FullyPaid = 4     // Tam Ödenmiş — PaidAmount >= TotalPrice
}
