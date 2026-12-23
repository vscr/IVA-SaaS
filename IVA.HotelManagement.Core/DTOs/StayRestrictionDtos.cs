namespace IVA.HotelManagement.Core.DTOs;

/// <summary>Fiyatlandırma sayfasındaki kalış süresi kuralı satırı. <see cref="MinNights"/> 1 = en az gece kuralı yok;
/// <see cref="MaxNights"/> null = en çok gece kuralı yok.</summary>
public sealed record StayRestrictionListDto(int Id, int RoomId, string RoomCode, string RoomName,
    DateTime StartDate, DateTime EndDate, int MinNights, int? MaxNights = null);

/// <summary>
/// Fiyatlandırma sayfasındaki giriş/çıkış kapalı ve satışı durdurulan günler; aynı odanın aynı türden, aralarında en fazla
/// bir haftalık boşluk olan günleri tek satırda (haftanın günü seçilerek girilen kural tek satır görünsün). <see cref="Ids"/>
/// satırdaki günlerin kayıtları; <see cref="Weekdays"/> günler kesintisizse boş, değilse satırdaki haftanın günleri.
/// </summary>
public sealed record StayDayClosureListDto(IReadOnlyList<int> Ids, int RoomId, string RoomCode, string RoomName,
    DateTime StartDate, DateTime EndDate, int DayCount, bool ClosedToArrival, bool ClosedToDeparture,
    IReadOnlyList<DayOfWeek> Weekdays, bool StopSell = false);
