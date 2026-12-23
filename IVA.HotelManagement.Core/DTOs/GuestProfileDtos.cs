namespace IVA.HotelManagement.Core.DTOs;

// Heritage misafir profili: konaklama sayıları Gelmedi ve İptal durumlarını dışlar.
// Misafir = aynı GuestKey'i taşıyan rezervasyonlar (acente rezervasyonları hariç,
// "eski misafir" rozetiyle aynı kapsam). Bağlantılar misafirin bir rezervasyon numarasıyla kurulur; telefon/e-posta adrese yazılmaz.

/// <summary>Misafirler listesindeki satır.</summary>
public sealed class GuestListItemDto
{
    /// <summary>Profil adresi bu rezervasyonla kurulur (misafirin en son rezervasyonu).</summary>
    public int ReservationId { get; set; }
    public string GuestName { get; set; } = string.Empty;
    public string? GuestPhone { get; set; }
    public string? GuestEmail { get; set; }
    /// <summary>Konaklama sayısı: İptal/Gelmedi hariç, farklı giriş günü.</summary>
    public int StayCount { get; set; }
    public int Nights { get; set; }
    /// <summary>Konaklama geliri; İptal/Gelmedi için yalnız alınan tutar.</summary>
    public decimal Revenue { get; set; }
    public DateTime? LastStay { get; set; }
    public DateTime? NextStay { get; set; }
    public int CancelledCount { get; set; }
    public int NoShowCount { get; set; }
    public bool IsBlacklisted { get; set; }
    public bool HasNote { get; set; }
}

public sealed class GuestListQuery
{
    public string? Search { get; set; }
    /// <summary>null = hepsi, "returning" = birden çok konaklama, "blacklist" = kara liste, "note" = notu olanlar.</summary>
    public string? Filter { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 25;
}

/// <summary>Profil sayfası ve rezervasyon detayındaki misafir kartı.</summary>
public sealed class GuestProfileDto
{
    /// <summary>Profilin açıldığı rezervasyon.</summary>
    public int ReservationId { get; set; }
    /// <summary>Telefon ve e-posta yok: misafir tanınamaz, not tutulamaz.</summary>
    public bool HasKey { get; set; }
    /// <summary>Acente rezervasyonu: profil kapsamı dışında (telefon acenteye ait olabilir).</summary>
    public bool IsAgency { get; set; }
    public string GuestName { get; set; } = string.Empty;
    public string? GuestPhone { get; set; }
    public string? GuestEmail { get; set; }
    public string? Note { get; set; }
    public bool IsBlacklisted { get; set; }
    public DateTime? NoteUpdatedAt { get; set; }
    public string? NoteUpdatedBy { get; set; }

    public int StayCount { get; set; }
    public int Nights { get; set; }
    public decimal Revenue { get; set; }
    public decimal Paid { get; set; }
    /// <summary>Açık bakiye: odayı tutan (İptal/Gelmedi dışı) kayıtların kalanı.</summary>
    public decimal Balance { get; set; }
    public int CancelledCount { get; set; }
    public int NoShowCount { get; set; }
    /// <summary>Bu rezervasyon dışındaki konaklama sayısı (detay kartında "N önceki/diğer konaklama").</summary>
    public int OtherStayCount { get; set; }

    /// <summary>Yeniden eskiye.</summary>
    public List<GuestStayDto> Reservations { get; set; } = new();
}

public sealed class GuestStayDto
{
    public int Id { get; set; }
    public string RoomCode { get; set; } = string.Empty;
    public string RoomName { get; set; } = string.Empty;
    public DateTime CheckInDate { get; set; }
    public DateTime CheckOutDate { get; set; }
    public int Nights { get; set; }
    public string StatusRaw { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public decimal TotalPrice { get; set; }
    public decimal PaidAmount { get; set; }
    public string GuestName { get; set; } = string.Empty;
}

/// <summary>Panel formundaki anlık kontrol: bu telefon/e-posta tanınan bir misafir mi, kara listede mi?</summary>
public sealed class GuestLookupDto
{
    public bool Found { get; set; }
    public int ReservationId { get; set; }
    public string GuestName { get; set; } = string.Empty;
    public int StayCount { get; set; }
    public bool IsBlacklisted { get; set; }
    public string? Note { get; set; }
}

/// <summary>
/// Rezervasyon satırındaki misafir rozetleri (liste, detay, Bugün): "Eski Misafir" (bu girişten kesin önce, iptal dışı,
/// acente dışı başka konaklama var) ve kara liste. Heritage ReservationService.ResolveReturningGuest + GuestProfiles.
/// </summary>
public readonly record struct GuestBadge(bool IsReturning, int PriorStays, bool IsBlacklisted);
