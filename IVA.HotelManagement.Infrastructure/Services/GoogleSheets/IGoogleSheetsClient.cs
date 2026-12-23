namespace IVA.HotelManagement.Infrastructure.Services.GoogleSheets;

/// <summary>Bir güne ait, sekmede tek satıra yazılacak veri.</summary>
public class RoomDayRow
{
    public DateTime Date { get; set; }
    public string GuestName { get; set; } = string.Empty;   // F: Müşteri Adı ("----" = boş gün)
    public string GuestCount { get; set; } = string.Empty;  // G: Sayısı
    public string Price { get; set; } = string.Empty;       // N: Fiyat (günlük pay)
    public string Paid { get; set; } = string.Empty;        // O: Ödenen (günlük pay)
    public string Currency { get; set; } = string.Empty;     // P: Para Birimi
    public string PaymentMethod { get; set; } = string.Empty; // Q: Ödeme Şekli
    public string Note { get; set; } = string.Empty;         // S: NOT
    public string Id { get; set; } = string.Empty;           // T: Rezervasyon Id (eşleştirme/tam senkron)
}

public class ExpenseRow
{
    public DateTime Date { get; set; }
    public string Category { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public decimal Amount { get; set; }
}

public interface IGoogleSheetsClient
{
    /// <summary>Bir sekmenin A kolonundaki tarihleri okuyup DateTime -> satır numarası eşlemesi çıkarır.
    /// Sekmedeki gün satırları sabit/önceden hazır olduğu için biz asla yeni satır eklemeyiz,
    /// sadece mevcut satırların F,G,N,O,P,Q,S,T kolonlarını günceleriz.</summary>
    Task<Dictionary<DateTime, int>> GetDateRowMapAsync(string tabName);

    /// <summary>Belirtilen kolonun (örn. "F" veya "A") DOLU hücrelerini satır numarasıyla birlikte döner.
    /// "Zaten doluysa üzerine yazma" kontrolü ve gider sekmesinde "son kullanılan satır"ı
    /// bulmak için kullanılır.</summary>
    Task<Dictionary<int, string>> GetColumnValuesAsync(string tabName, string columnLetter);

    /// <summary>Verilen satırlar için F,G,N,O,P,Q,S,T kolonlarını TEK bir batchUpdate çağrısıyla yazar.
    /// Çağıran taraf (GoogleSheetsSyncService), zaten dolu olan satırları bu dictionary'e HİÇ
    /// eklememekle yükümlüdür — bu metot kendisine verileni sorgusuzca yazar.</summary>
    Task WriteRoomDaysAsync(string tabName, Dictionary<int, RoomDayRow> rowsByRowNumber);

    /// <summary>Genel giderler sekmesine, startRow'dan başlayarak ardışık satırlara yazar
    /// (Google'ın "akıllı" Append tablo-algılama sezgiselinin büyük boş satır bırakmasını
    /// önlemek için; startRow çağıran tarafından, mevcut son dolu satır + 1 olarak hesaplanır).</summary>
    Task WriteExpenseRowsAsync(string tabName, int startRow, IReadOnlyList<ExpenseRow> rows);
}
