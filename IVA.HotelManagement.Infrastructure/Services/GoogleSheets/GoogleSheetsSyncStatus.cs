using System.Text.Json;

namespace IVA.HotelManagement.Infrastructure.Services.GoogleSheets;

/// <summary>Bir senkron satırının (oda ya da giderler) sonucu.</summary>
public enum GoogleSheetsLineKind
{
    /// <summary>Yazıldı ya da yazılacak bir şey yoktu (yeni gider yok).</summary>
    Written,
    /// <summary>Hata vermeden atlandı: sekmede tarih satırı yok ya da tarihler aralığa değmiyor.</summary>
    Skipped,
    Error
}

public sealed record GoogleSheetsSyncLine(GoogleSheetsLineKind Kind, string Text);

/// <summary>
/// 22.10.2026: son senkronun sonucu. Canlıda yalnız Warning+ loglandığı için başarılı bir senkron
/// hiç iz bırakmıyordu; "senkron oluyor mu?" sorusu tahmine kalıyordu. Her çalışma (otomatik ya da
/// elle) sonucu SiteSettings'e yazar, Google Sheets ayar sayfası okur. Yeni tablo yok.
/// </summary>
public sealed record GoogleSheetsSyncStatus(
    DateTime AtUtc,
    bool Manual,
    IReadOnlyList<GoogleSheetsSyncLine> Lines,
    string? Error = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Hiçbir satır yazılamadıysa (ya da senkron başlamadan düştüyse) başarısız; bir satır
    /// atlandı ya da hata verdiyse kısmen; hepsi yazıldıysa başarılı.</summary>
    public GoogleSheetsSyncOutcome Outcome =>
        Error != null || Lines.Count == 0 || Lines.All(l => l.Kind == GoogleSheetsLineKind.Error)
            ? GoogleSheetsSyncOutcome.Failed
            : Lines.All(l => l.Kind == GoogleSheetsLineKind.Written)
                ? GoogleSheetsSyncOutcome.Succeeded
                : GoogleSheetsSyncOutcome.Partial;

    public string Serialize() => JsonSerializer.Serialize(this, Json);

    /// <summary>Bozuk ya da eski biçimli değer sayfayı düşürmez: "kayıt yok" sayılır.</summary>
    public static GoogleSheetsSyncStatus? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<GoogleSheetsSyncStatus>(json, Json); }
        catch (JsonException) { return null; }
    }

    /// <summary>Son başarılı senkron iki aralıktan eskiyse (ya da hiç yoksa) uyarı verilir.
    /// Paylaşımlı hostingde IIS boşta kalan uygulamayı kapatır; o sürede döngü çalışmaz.</summary>
    public static bool IsStale(DateTime? lastSuccessUtc, int intervalMinutes, DateTime nowUtc) =>
        lastSuccessUtc is not { } last || nowUtc - last > TimeSpan.FromMinutes(2 * Math.Max(5, intervalMinutes));

    /// <summary>Uzak hata metni sır içerebilir; yalnız sabit açıklama kullanılır.</summary>
    public static string ShortError(Exception ex) => "Google bağlantısı başarısız.";
}

public enum GoogleSheetsSyncOutcome { Succeeded, Partial, Failed }
