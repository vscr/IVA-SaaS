namespace IVA.HotelManagement.Core.DTOs;

// Heritage T3c: Dashboard ("Bugün") yalnızca GÜNLÜKTÜR (bugünün operasyonu + bugünün parası).
// Yıllık/aylık grafikler Raporlar sayfasında; burada tekrar hesaplanmaz.
public class DashboardDto
{
    public DateTime Date { get; set; }

    // === Operasyon (bugün) ===
    public int TotalRooms { get; set; }
    public int OccupiedRooms { get; set; }          // bu gece dolu oda (Onaylı/Konaklıyor)
    public double OccupancyRate { get; set; }
    public int InHouseGuests { get; set; }          // bu gece otelde kalan kişi (çocuk dahil)
    public int PendingReservations { get; set; }    // onay işi sayısı: GRP grubu veya bağımsız tekli (tarihten bağımsız)

    public List<DashboardStayDto> Arrivals { get; set; } = new();     // bugün giriş
    public List<DashboardStayDto> Departures { get; set; } = new();   // bugün çıkış
    /// <summary>16.11.2026 günlük durum kartı: girişi bugün ya da önce, çıkışı bugünden sonra olan (Onaylı/Konaklıyor) kayıtlar.</summary>
    public List<DashboardStayDto> InHouse { get; set; } = new();
    public List<DashboardStayDto> OverdueDepartures { get; set; } = new();
    public List<DashboardStayDto> PendingList { get; set; } = new();  // onay bekleyenler (ilk 8)
    public List<DashboardStayDto> RecentList { get; set; } = new();   // en son alınan rezervasyonlar (iptal hariç, ilk 8)
    public List<DashboardRoomStatusDto> Rooms { get; set; } = new();  // oda oda bugünün durumu
    /// <summary>"Geldi mi?" — girişi son günlerde geçmiş, hâlâ Onaylı (giriş yapılmamış) kayıtlar.</summary>
    public List<DashboardStayDto> ArrivalCheckList { get; set; } = new();
    /// <summary>"Yaklaşan" (21.11.2026): girişi yarın ya da sonra olan Onaylı/Bekleyen en yakın 10 kayıt (giriş tarihi, sonra kayıt anı).</summary>
    public List<DashboardStayDto> Upcoming { get; set; } = new();

    // === Para (bugün) ===
    public decimal TonightRevenue { get; set; }      // bu gece dolu odaların gecelik ücreti toplamı
    public decimal OpenBalance { get; set; }         // bugün otelde olan misafirlerin kalan bakiyesi
    public int NewReservationCount { get; set; }     // bugün alınan rezervasyon (iptal hariç)
    public decimal NewReservationAmount { get; set; }
    public decimal TodayExpenses { get; set; }       // tarihi bugün olan giderler
    /// <summary>Bugün tahsilat defterine giren net tutar (tahsilat − iade − geri alma; "Önceki kayıt" hariç).</summary>
    public decimal CashNet { get; set; }
    /// <summary>Yönteme göre bugünkü net kasa (yalnız satırı olan yöntemler).</summary>
    public List<DashboardCashMethodDto> CashMethods { get; set; } = new();

    // === Karar bekleyen kart ödemeleri (tarihten bağımsız) ===
    /// <summary>Sağlayıcıda tahsil edilmiş ama rezervasyona işlenmemiş ya da iade sonucu bilinmeyen ödeme sayısı.</summary>
    public int PaymentAttentionCount { get; set; }
    /// <summary>Bu ödemelerin en yenileri (ilk 8); yalnız rezervasyon detayında görünüyordu.</summary>
    public List<DashboardPaymentAttentionDto> PaymentAttention { get; set; } = new();
}

public class DashboardPaymentAttentionDto
{
    public int PaymentId { get; set; }
    public int ReservationId { get; set; }
    public string GuestName { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "TRY";
    /// <summary>ReviewRequired ya da RefundUnknown.</summary>
    public string Status { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }          // UTC
}

public class DashboardCashMethodDto
{
    public string Name { get; set; } = string.Empty;
    public decimal Net { get; set; }
}

public class DashboardStayDto
{
    public int RoomCount { get; set; } = 1;
    public bool MixedDates { get; set; }
    /// <summary>Beklemedeki kartla ödemeli rezervasyonda ödeme alınamadı / bekleniyor / kontrol ediliyor.</summary>
    public IVA.HotelManagement.Core.Helpers.GuestCardPaymentState CardPaymentState { get; set; }
    /// <summary>B4: beklemede, kısmi ödeme alınmış ama ön ödeme tamamlanmamış (grupta toplam); 0 = açık yok.</summary>
    public decimal DepositShortfall { get; set; }
    public int Id { get; set; }
    public string GuestName { get; set; } = string.Empty;
    /// <summary>Günlük durum kartındaki WhatsApp bağlantısı için (takvimdeki günlük listede de görünüyordu).</summary>
    public string? GuestPhone { get; set; }
    /// <summary>Heritage Faz 6.8b: misafir kara listede — kırmızı rozet (online gelen rezervasyon da burada görünür).</summary>
    public bool IsBlacklistedGuest { get; set; }
    public string RoomName { get; set; } = string.Empty;
    public string RoomCode { get; set; } = string.Empty;
    public DateTime CheckInDate { get; set; }
    public DateTime CheckOutDate { get; set; }
    public int Nights { get; set; }
    public int GuestCount { get; set; }
    public int ChildCount { get; set; }
    public decimal TotalPrice { get; set; }
    public decimal Balance { get; set; }             // kalan (negatife düşmez)
    public string Status { get; set; } = string.Empty;       // Türkçe etiket
    public string StatusClass { get; set; } = string.Empty;  // status-badge sınıfı
    /// <summary>Günlük durum kartı: hangi hızlı işlemin (giriş/çıkış/tahsilat) sunulacağı bu duruma göre seçilir.</summary>
    public IVA.HotelManagement.Core.Enums.ReservationStatus StatusCode { get; set; }
    public string Source { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }          // UTC (kayıt anı)
}

public enum DashboardRoomState
{
    Free,         // boş
    Occupied,     // dolu, bugün hareket yok
    Arrival,      // bugün giriş
    Departure,    // bugün çıkış, yeni giriş yok
    Turnover,     // bugün çıkış + aynı gün giriş
    Blocked       // kapalı (elle/kanal kapatması)
}

public class DashboardRoomStatusDto
{
    public int RoomId { get; set; }
    public string RoomCode { get; set; } = string.Empty;
    public string RoomName { get; set; } = string.Empty;
    public DashboardRoomState State { get; set; }
    public int? OverdueReservationId { get; set; }
    public string? GuestName { get; set; }           // bu gece kalan (ya da bugün çıkan) misafir
    public int? ReservationId { get; set; }
}
