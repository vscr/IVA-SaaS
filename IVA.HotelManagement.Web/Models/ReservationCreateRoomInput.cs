using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Web.Models;

/// <summary>
/// Panel Yeni Rezervasyon (14.11.2026, çok odalı): ilk oda kartı formun eski alanlarıyla gelir (RoomId, GuestCount,
/// ChildCount, ChildAges, TotalPrice); ikinci ve sonraki kartlar "ExtraRooms[i].…" adıyla bu modele bağlanır.
/// Tarihler, misafir, ödeme, plan, durum ve not bütün odalarda ortaktır.
/// </summary>
public sealed class ReservationCreateRoomInput
{
    public int RoomId { get; set; }

    [Range(1, 8, ErrorMessage = "Kişi sayısı 1–8 arasında olmalıdır.")]
    public int GuestCount { get; set; } = 1;

    [Range(0, 8, ErrorMessage = "Çocuk sayısı 0–8 arasında olmalıdır.")]
    public int ChildCount { get; set; }

    public List<int>? ChildAges { get; set; }

    [Range(0, double.MaxValue, ErrorMessage = "Toplam fiyat negatif olamaz.")]
    public decimal TotalPrice { get; set; }
}
