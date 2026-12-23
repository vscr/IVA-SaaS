namespace IVA.HotelManagement.Core.Enums;

/// <summary>
/// Pansiyon tipi (öğün kapsamı). Sabit liste — otel kendi tipini ekleyemez; adlar çeviriden gelir (BoardTypes).
/// Sayısal değerler veritabanına yazılır (RatePlans.BoardType, Reservations.BoardType): DEĞİŞTİRME, yalnız sona ekle.
/// </summary>
public enum BoardType
{
    RoomOnly = 0,
    BedAndBreakfast = 1,
    HalfBoard = 2,
    FullBoard = 3,
    AllInclusive = 4
}
