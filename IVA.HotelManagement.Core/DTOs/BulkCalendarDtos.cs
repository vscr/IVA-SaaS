namespace IVA.HotelManagement.Core.DTOs;

public enum BulkCalendarAction
{
    SetPrice = 0,   // sezon fiyatı ekle
    Close = 1,      // satışa kapat (manuel bloke)
    Open = 2,       // satışa aç (yalnız manuel blokeleri kaldırır)
    MinStay = 3,    // en az gece kuralı (0/1/boş = kuralı kaldır)
    ArrivalDeparture = 4, // giriş/çıkış kapalı günler (iki kutu da boş = kaldır)
    MaxStay = 5,    // en çok gece kuralı (0/boş = kuralı kaldır)
    StopSell = 6    // satışı durdur (kutu boş = seçilen günlerde kaldır)
}

/// <summary>
/// Toplu takvim güncellemesinin bir satırı: bir veya daha çok oda + tarih aralığı (bitiş günü dahil) + işlem.
/// Heritage T3d: satır birden çok oda alabilir (<see cref="RoomIds"/>); servis satırı oda başına açar.
/// </summary>
public class BulkCalendarRowDto
{
    /// <summary>Tek oda (eski form ve testler). <see cref="RoomIds"/> ile birlikte verilirse ikisi birleşir.</summary>
    public int RoomId { get; set; }
    public List<int> RoomIds { get; set; } = [];
    public BulkCalendarAction Action { get; set; }
    public DateTime? StartDate { get; set; }
    public DateTime? EndDate { get; set; }
    public decimal? Price { get; set; }
    public string? SeasonName { get; set; }
    /// <summary>"En az gece" satırında gece sayısı. Boş, 0 ya da 1 = seçilen günlerde kural kaldırılır.</summary>
    public int? MinNights { get; set; }

    /// <summary>"Giriş/çıkış kapat" satırı: seçilen günlerde giriş ve/veya çıkış kapalı. İkisi de
    /// işaretsizse seçilen günlerin kapanışı kaldırılır.</summary>
    public bool ClosedToArrival { get; set; }
    public bool ClosedToDeparture { get; set; }
    /// <summary>"En çok gece" satırında gece sayısı. Boş ya da 0 = seçilen günlerde kural kaldırılır.</summary>
    public int? MaxNights { get; set; }
    /// <summary>"Satışı durdur" satırı: işaretliyse seçilen gecelerde satış durur, işaretsizse durdurma kalkar.</summary>
    public bool StopSell { get; set; }
    /// <summary>Yalnız bu haftanın günleri (boş = aralıktaki bütün günler). Yalnız "Giriş/çıkış kapat" ve "Satışı durdur" satırında.</summary>
    public List<DayOfWeek> Weekdays { get; set; } = [];

    /// <summary>
    /// Oda tipi seçimi (22.11.2026, fiyat sadeleştirme 2. aşama): servis her tipi kayıt anındaki bütün aktif odalarına açar
    /// (tenant filtresiyle; başka otelin tipi bulunamaz ve satır reddedilir). <see cref="RoomIds"/> ile birlikte verilebilir
    /// (tipsiz odalar ayrı seçilir).
    /// </summary>
    public List<int> RoomTypeIds { get; set; } = [];

    /// <summary>Satırın uygulanacağı odalar (tekrarsız, sıfırdan büyük). Tip seçimi bunlara dahil değildir.</summary>
    public IReadOnlyList<int> SelectedRoomIds =>
        RoomIds.Append(RoomId).Where(id => id > 0).Distinct().ToList();

    /// <summary>Satırda seçilen oda tipleri (tekrarsız, sıfırdan büyük).</summary>
    public IReadOnlyList<int> SelectedRoomTypeIds => RoomTypeIds.Where(id => id > 0).Distinct().ToList();

    /// <summary>Formda boş bırakılmış satır (yok sayılır).</summary>
    public bool IsEmpty => SelectedRoomIds.Count == 0 && SelectedRoomTypeIds.Count == 0 && StartDate == null && EndDate == null && Price == null && MinNights == null && MaxNights == null && string.IsNullOrWhiteSpace(SeasonName);
}

/// <summary>
/// Toplu güncelleme sonucu. Success=false ise hiçbir değişiklik yapılmamıştır (Errors satır numaralı).
/// <see cref="SeasonsAdjusted"/>: üzerine yazma açıkken kısaltılan, bölünen ya da silinen kayıtlı sezon sayısı.
/// </summary>
public sealed record BulkCalendarResult(bool Success, IReadOnlyList<string> Errors, int PricesCreated, int NightsClosed,
    int ClosuresRemoved, int SkippedReserved, int SkippedAlreadyClosed, int SkippedPast, int SeasonsAdjusted = 0,
    int StayRulesSet = 0, int StayRulesRemoved = 0, int DayClosuresSet = 0, int DayClosuresRemoved = 0,
    int MaxStayRulesSet = 0, int MaxStayRulesRemoved = 0, int StopSellSet = 0, int StopSellRemoved = 0);

/// <summary>
/// Fiyat ve Satış Takvimi onay özeti (14.11.2026): kaydetmeden, bugünkü veriden hesaplanır. <see cref="Success"/>=false ise
/// <see cref="Errors"/> kayıttaki doğrulamanın aynısıdır; <see cref="NeedsReplaceSeasons"/> kayıtlı sezonla çakışmayı bildirir
/// ("üzerine yaz" işaretlenirse kaydedilebilir).
/// </summary>
public sealed class BulkCalendarPreview
{
    public bool Success { get; set; }
    public IReadOnlyList<string> Errors { get; set; } = [];
    public bool NeedsReplaceSeasons { get; set; }
    /// <summary>Etkilenen farklı oda ve gün sayısı (bütün satırlar birlikte).</summary>
    public int RoomCount { get; set; }
    public int DayCount { get; set; }
    /// <summary>"2 oda · 12 gün".</summary>
    public string Headline { get; set; } = "";
    public IReadOnlyList<BulkCalendarPreviewLine> Lines { get; set; } = [];
}

/// <summary>Onay özetinde bir satır (değişiklik): eski → yeni değerler ve sayılar. Gece sayıları oda × gündür.</summary>
public sealed class BulkCalendarPreviewLine
{
    public int Line { get; set; }
    public BulkCalendarAction Action { get; set; }
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public int RoomCount { get; set; }
    public IReadOnlyList<string> RoomNames { get; set; } = [];
    /// <summary>İşlemin uygulanacağı gün sayısı (kural satırlarında bugünden itibaren ve seçilen haftanın günleri).</summary>
    public int DayCount { get; set; }
    /// <summary>Oda × gün.</summary>
    public int Nights { get; set; }
    /// <summary>Değeri gerçekten değişecek oda-gecesi (kapatmada kapanacak, açmada açılacak gece).</summary>
    public int Changes { get; set; }

    public decimal? OldPriceMin { get; set; }
    public decimal? OldPriceMax { get; set; }
    public decimal? NewPrice { get; set; }
    /// <summary>Kayıtlı sezon fiyatı olan gece sayısı (üzerine yazılırsa yerini yeni fiyat alır).</summary>
    public int SeasonNights { get; set; }
    public bool ReplacesSeasons { get; set; }

    public int SkippedReserved { get; set; }
    public int SkippedAlreadyClosed { get; set; }
    public int SkippedPast { get; set; }
    /// <summary>Açmada: yalnız kanal takviminden (Booking/Airbnb) kapalı olduğu için kapalı kalacak gece.</summary>
    public int StaysClosed { get; set; }

    /// <summary>En az / en çok gece: şimdiki farklı değerler (null = kural yok) ve yeni değer (null = kural kalkar).</summary>
    public IReadOnlyList<int?> OldNights { get; set; } = [];
    public int? NewNights { get; set; }

    public bool ClosedToArrival { get; set; }
    public bool ClosedToDeparture { get; set; }
    public bool StopSell { get; set; }
    /// <summary>Giriş/çıkış ya da satış durdurma şu an açık olan oda-gecesi.</summary>
    public int CurrentlyOn { get; set; }

    /// <summary>"Bungalov 1 · 23–30 Kasım" (oda adları en fazla üç, fazlası "5 oda").</summary>
    public string Title { get; set; } = "";
    /// <summary>"Fiyat: 2.500–2.800 ₺ → 3.000 ₺", "12 gün satışa kapanacak" gibi tek satır.</summary>
    public string Summary { get; set; } = "";
    public IReadOnlyList<string> Notes { get; set; } = [];
}
