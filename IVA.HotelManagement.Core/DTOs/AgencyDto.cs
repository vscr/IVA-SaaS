using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.DTOs;

public class AgencyDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public bool CanCreateConfirmedReservations { get; set; }
    public DateTime? LastLoginAt { get; set; }
    public string? Notes { get; set; }
    public List<AgencyUserDto> Users { get; set; } = new();
    public List<AgencyRoomPriceDto> RoomPrices { get; set; } = new();
}

public class AgencyUserDto
{
    public int Id { get; set; }
    public int AgencyId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public bool HasPassword { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string SecurityStamp { get; set; } = string.Empty;
}

public class AgencyUserCreateDto
{
    public string Name { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
    [DataType(DataType.Password)]
    public string Password { get; set; } = string.Empty;
}

public class AgencyRoomPriceDto
{
    public int Id { get; set; }
    public int AgencyId { get; set; }
    public int RoomId { get; set; }
    public string RoomName { get; set; } = string.Empty;
    public string RoomCode { get; set; } = string.Empty;
    public decimal PricePerNight { get; set; }
}

public class AgencyCreateDto
{
    [Required(ErrorMessage = "Acente adı zorunludur.")]
    [StringLength(200, ErrorMessage = "Acente adı en fazla 200 karakter olabilir.")]
    public string Name { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
    public bool CanCreateConfirmedReservations { get; set; }
    public string? Notes { get; set; }
}

public class AgencyLoginDto
{
    public string Phone { get; set; } = string.Empty;
}

public class AgencyReservationCreateDto
{
    public int RoomId { get; set; }
    public DateTime CheckInDate { get; set; }
    public DateTime CheckOutDate { get; set; }
    public string GuestName { get; set; } = string.Empty;
    public int GuestCount { get; set; }
    public int ChildCount { get; set; }
    public List<int>? ChildAges { get; set; }
    public int? RatePlanId { get; set; }
    public string? Notes { get; set; }
}

/// <summary>Acente kendi rezervasyonunu günceller. Oda/tarih/kişi/fiyat seçeneği değiştirilebilir.</summary>
public class AgencyReservationUpdateDto
{
    public int RoomId { get; set; }
    public DateTime CheckInDate { get; set; }
    public DateTime CheckOutDate { get; set; }
    public string GuestName { get; set; } = string.Empty;
    public int GuestCount { get; set; }
    public int ChildCount { get; set; }
    public List<int>? ChildAges { get; set; }
    public int? RatePlanId { get; set; }
    public string? Notes { get; set; }
}

/// <summary>Acente A-a: panel listesindeki acente satırı. Bakiye ve son rezervasyon mevcut rezervasyonlardan hesaplanır.</summary>
public class AgencySummaryDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public bool CanCreateConfirmedReservations { get; set; }
    public string? Notes { get; set; }
    /// <summary>UTC.</summary>
    public DateTime? LastLoginAt { get; set; }
    public int UserCount { get; set; }
    public int ReservationCount { get; set; }
    public int PendingCount { get; set; }
    /// <summary>En son oluşturulan rezervasyonun oluşturulma anı (UTC).</summary>
    public DateTime? LastReservationAt { get; set; }
    /// <summary>Açık bakiye: ekstre kuralıyla (<see cref="AgencyStatementRules"/>) bütün rezervasyonların kalan toplamı.</summary>
    public decimal OpenBalance { get; set; }
}

/// <summary>Acente A-a: onay bekleyen acente talebi (yalnız <c>AgencyId</c> dolu ve beklemede).</summary>
public class AgencyRequestDto
{
    public int Id { get; set; }
    public int AgencyId { get; set; }
    public string AgencyName { get; set; } = string.Empty;
    public string RoomCode { get; set; } = string.Empty;
    public string RoomName { get; set; } = string.Empty;
    public string GuestName { get; set; } = string.Empty;
    public int GuestCount { get; set; }
    public int ChildCount { get; set; }
    public string? ChildAges { get; set; }
    public bool BreakfastIncluded { get; set; }
    public DateTime CheckInDate { get; set; }
    public DateTime CheckOutDate { get; set; }
    public int Nights => (CheckOutDate.Date - CheckInDate.Date).Days;
    public decimal TotalPrice { get; set; }
    /// <summary>Talebi yapan acente kullanıcısı (rezervasyon notunun başlığından; güncellenen talepte bilinmez).</summary>
    public string? AgentName { get; set; }
    /// <summary>Acentenin yazdığı not (başlık ayrılmış).</summary>
    public string? AgencyNote { get; set; }
    /// <summary>UTC.</summary>
    public DateTime CreatedAt { get; set; }
    /// <summary>Acente düzenlediyse son düzenleme anı (UTC).</summary>
    public DateTime? UpdatedAt { get; set; }
}

/// <summary>Acente A-a: çekmecedeki Rezervasyonlar sekmesi (Yaklaşan / Geçmiş / İptal).</summary>
public class AgencyReservationGroupsDto
{
    public List<AgencyReservationListDto> Upcoming { get; set; } = new();
    public List<AgencyReservationListDto> Past { get; set; } = new();
    public List<AgencyReservationListDto> Cancelled { get; set; } = new();
    public int PastTotal { get; set; }
    public int CancelledTotal { get; set; }
    public int Total => Upcoming.Count + PastTotal + CancelledTotal;
}

/// <summary>Acente A-a: dönem ekstresi. Dönem giriş tarihine göredir; onay bekleyen talepler ekstreye girmez.</summary>
public class AgencyStatementDto
{
    public int AgencyId { get; set; }
    public string AgencyName { get; set; } = string.Empty;
    public DateTime From { get; set; }
    public DateTime To { get; set; }
    public List<AgencyStatementRowDto> Rows { get; set; } = new();
    public decimal TotalAmount => Rows.Sum(r => r.Amount);
    public decimal TotalPaid => Rows.Sum(r => r.Paid);
    public decimal TotalRemaining => Rows.Sum(r => r.Remaining);
}

public class AgencyStatementRowDto
{
    public IVA.HotelManagement.Core.Enums.BoardType? BoardType { get; set; }
    public string? RatePlanName { get; set; }
    public bool BreakfastIncluded { get; set; }

    public int ReservationId { get; set; }
    public string GuestName { get; set; } = string.Empty;
    public string RoomCode { get; set; } = string.Empty;
    public string RoomName { get; set; } = string.Empty;
    public DateTime CheckInDate { get; set; }
    public DateTime CheckOutDate { get; set; }
    public int Nights => (CheckOutDate.Date - CheckInDate.Date).Days;
    public IVA.HotelManagement.Core.Enums.ReservationStatus Status { get; set; }
    /// <summary>Rezervasyon tutarı (iptalde elde kalan tahsilat).</summary>
    public decimal Amount { get; set; }
    /// <summary>Net ödenen (tahsilat eksi iade/geri alma; <c>Reservation.PaidAmount</c>).</summary>
    public decimal Paid { get; set; }
    public decimal Remaining { get; set; }
    /// <summary>Tahsilat defteri satırları (<c>PaymentEntries</c>), tarih sırasıyla.</summary>
    public List<AgencyStatementPaymentDto> Payments { get; set; } = new();
}

public class AgencyStatementPaymentDto
{
    public DateTime Date { get; set; }
    public decimal Amount { get; set; }
    public IVA.HotelManagement.Core.Enums.PaymentEntryKind Kind { get; set; }
}

/// <summary>
/// Ekstre ve açık bakiye için tek hesap kuralı (panel ve sonraki portal ekstresi aynı kuralı kullanır):
/// onay bekleyen talep borç doğurmaz (ekstrede yok); iptal edilen rezervasyonun tutarı elde kalan net tahsilattır, kalanı
/// sıfırdır (iade edilen tutar düşer, borç ya da alacak doğmaz); diğer durumlarda tutar rezervasyon tutarı, kalan
/// tutar eksi net ödenendir (fazla ödeme eksi kalan olarak görünür).
/// </summary>
public static class AgencyStatementRules
{
    public static bool Billable(IVA.HotelManagement.Core.Enums.ReservationStatus status) =>
        status != IVA.HotelManagement.Core.Enums.ReservationStatus.Pending;

    public static (decimal Amount, decimal Remaining) Amounts(IVA.HotelManagement.Core.Enums.ReservationStatus status, decimal total, decimal paid) =>
        status == IVA.HotelManagement.Core.Enums.ReservationStatus.Cancelled ? (paid, 0m) : (total, total - paid);
}

public class AgencyReservationListDto
{
    public IVA.HotelManagement.Core.Enums.BoardType? BoardType { get; set; }
    public string? RatePlanName { get; set; }

    public int Id { get; set; }
    public int RoomId { get; set; }
    public string RoomName { get; set; } = string.Empty;
    public string RoomCode { get; set; } = string.Empty;
    public string GuestName { get; set; } = string.Empty;
    public int GuestCount { get; set; }
    public int ChildCount { get; set; }
    public string? ChildAges { get; set; }
    public DateTime CheckInDate { get; set; }
    public DateTime CheckOutDate { get; set; }
    public int NightCount { get; set; }
    public decimal TotalPrice { get; set; }
    public decimal PaidAmount { get; set; }
    public decimal RemainingBalance => TotalPrice - PaidAmount;
    public bool BreakfastIncluded { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}

public sealed record AgencyPriceOption(int? RatePlanId, string? RatePlanName,
    IVA.HotelManagement.Core.Enums.BoardType BoardType, decimal Total)
{
    public string BoardName => IVA.HotelManagement.Core.Helpers.BoardTypes.TurkishName(BoardType);
    public string Label => RatePlanName == null ? $"Standart · {BoardName}" : $"{RatePlanName} · {BoardName}";
}

public sealed record AgencyPriceQuote(AgencyPriceOption? Selected, IReadOnlyList<AgencyPriceOption> Options, string? Error = null)
{
    public bool Success => Selected != null && Error == null;
    public decimal Total => Selected?.Total ?? 0;
    public static AgencyPriceQuote Fail(string error) => new(null, [], error);
}
