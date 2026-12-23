using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Infrastructure.Services;

/// <summary>
/// Heritage PassportOcrService: Google Cloud Vision ile pasaport (MRZ) ve T.C. kimlik kartı okuma. Görüntüler doğrudan, PDF'in ilk
/// sayfası satır içi işlenir; dosya diske yazılmaz, yalnız çıkarılan alanlar döner (yetkili kontrol edip kaydeder).
/// SaaS (docs/PASSPORT_OCR_VISION.md): kimlik sırası (1) otelin platform yöneticisince girilen API anahtarı (şifreli, otel bazlı;
/// Vision REST, anahtar yalnız başlıkta), (2) platform servis hesabı (<c>GoogleVision:CredentialsPath</c> /
/// <c>GoogleVision:CredentialsJson</c>), (3) yok: okuma kapalı. Scoped: anahtar her istekte geçerli otelin bağlamında okunur,
/// oteller arasında paylaşılan istemci ya da önbellek yoktur (yalnız platform hesabının gRPC istemcisi tektir, o da otelden bağımsız).
/// Kullanım otel bazında platformun açtığı "Pasaport/kimlik okuma" modülüyle sınırlıdır (denetim controller'da).
/// Ön koşul: GCP projesinde Cloud Vision API açık ve faturalandırma etkin.
/// </summary>
public sealed class PassportOcrService(PlatformVisionClient platform, IGoogleVisionApi api, TenantVisionKeyStore keys,
    ILogger<PassportOcrService> logger, TimeProvider? clock = null) : IPassportOcrService
{
    public const string NotConfiguredMessage = "Pasaport/kimlik okuma bu otel için ayarlanmamış (Google Vision anahtarı yok). Platform yöneticisine bildirin.";

    private bool _resolved;
    private string? _tenantKey;

    // İstek (scope) başına bir kez okunur; scope otel bağlamına bağlı olduğundan başka otele taşınmaz.
    private async Task<string?> TenantKeyAsync(CancellationToken ct)
    {
        if (_resolved) return _tenantKey;
        _tenantKey = await keys.GetApiKeyAsync(ct);
        _resolved = true;
        return _tenantKey;
    }

    public async Task<bool> IsConfiguredAsync(CancellationToken cancellationToken = default) =>
        await TenantKeyAsync(cancellationToken) != null || platform.IsConfigured;

    /// <summary>Okuyucu: otelin anahtarı varsa REST, yoksa platform hesabı. Hiçbiri yoksa hata metni.</summary>
    private async Task<(Func<byte[], bool, CancellationToken, Task<string?>>? Read, string? Error)> ReaderAsync(CancellationToken ct)
    {
        if (await TenantKeyAsync(ct) is { } key)
            return ((bytes, pdf, c) => api.DetectTextAsync(key, bytes, pdf, c), null);
        if (!platform.IsConfigured) return (null, NotConfiguredMessage);
        var (client, error) = await platform.GetClientAsync(ct);
        if (client == null) return (null, error);
        return ((bytes, pdf, c) => pdf ? PlatformVisionClient.ExtractFromPdfAsync(client, bytes, c) : PlatformVisionClient.ExtractFromImageAsync(client, bytes, c), null);
    }

    private static bool IsPdf(byte[] fileBytes, string contentType) =>
        contentType.Contains("pdf", StringComparison.OrdinalIgnoreCase)
        || (fileBytes.Length > 4 && fileBytes[0] == '%' && fileBytes[1] == 'P' && fileBytes[2] == 'D' && fileBytes[3] == 'F');

    // Google'a giden ve yanıt alınan her çağrı sayılır (MRZ bulunmasa da Vision ücretlendirir). Sayaç hatası okumayı bozmaz.
    private async Task<string?> ReadAndCountAsync(Func<byte[], bool, CancellationToken, Task<string?>> read, byte[] bytes, bool pdf, CancellationToken ct)
    {
        var text = await read(bytes, pdf, ct);
        try { await keys.IncrementUsageAsync((clock ?? TimeProvider.System).GetUtcNow().UtcDateTime, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Vision okuma sayacı güncellenemedi. ErrorType={ErrorType}", ex.GetType().Name);
        }
        return text;
    }

    // Vision hatası günlüğe yalnız sınıfıyla yazılır (anahtar hiçbir yerde yok); otele genel ileti.
    private void LogVisionError(Exception ex, string what)
    {
        if (ex is VisionApiException vision)
            logger.LogError("{What} başarısız. Kind={Kind}, HttpStatus={HttpStatus}", what, vision.Kind, vision.HttpStatus);
        else
            logger.LogError(ex, "{What} başarısız.", what);
    }

    public async Task<PassportOcrResultDto> ExtractAsync(byte[] fileBytes, string contentType, CancellationToken cancellationToken = default)
    {
        if (fileBytes is null || fileBytes.Length == 0)
            return Fail("Boş dosya yüklendi.");

        var (read, readerError) = await ReaderAsync(cancellationToken);
        if (read == null) return Fail(readerError!);

        string? fullText;
        try
        {
            // SaaS farkı: Heritage MRZ bulunamazsa görüntüyü ImageSharp ile döndürüp dört kez daha deniyordu. ImageSharp 3.x'te
            // yüksek önemde açıklar, 4.x ücretli lisans istediği için alınmadı; Vision belge metni algılaması yönü kendisi
            // bulur, görüntü tek çağrıyla (yeniden kodlanmadan) gönderilir.
            fullText = await ReadAndCountAsync(read, fileBytes, IsPdf(fileBytes, contentType), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogVisionError(ex, "Vision OCR çağrısı");
            // SaaS: Google'ın hata metni proje bilgisini içerir; otele genel mesaj, ayrıntı günlükte.
            return Fail("Pasaport okunamadı (Google Vision hatası). Sorun sürerse platform yöneticisine bildirin.");
        }

        return FromText(fullText, MrzParser.Parse(fullText));
    }

    /// <summary>Vision metninden sonuç: MRZ alanları, basılı ad ve pasaport no yedeği, uyruk eşlemesi, eksik alan uyarısı.</summary>
    public static PassportOcrResultDto FromText(string? fullText, MrzParser.MrzResult? mrz = null)
    {
        mrz ??= MrzParser.Parse(fullText);
        if (string.IsNullOrWhiteSpace(fullText))
            return Fail("Görüntüden metin okunamadı. Daha net bir fotoğraf deneyin.");

        if (mrz == null)
        {
            // Teşhis: Vision'ın okuduğu MRZ benzeri satırları göster ki neden okunamadığı görülsün.
            var mrzLines = (fullText ?? "")
                .Split('\n', '\r')
                .Select(x => x.Trim())
                .Where(x => x.Count(c => c is '<' or '‹' or '«') >= 3)
                .Take(4)
                .ToList();
            var hint = mrzLines.Count > 0
                ? " Vision'ın okuduğu MRZ satırları: " + string.Join(" | ", mrzLines)
                : " (Vision MRZ benzeri satır bulamadı — fotoğrafın MRZ tarafı net ve tam görünüyor mu?)";
            return Fail("Pasaport MRZ bölgesi okunamadı." + hint);
        }

        var result = new PassportOcrResultDto
        {
            Success = true,
            FirstName = mrz.FirstName,
            LastName = mrz.LastName,
            DocumentNumber = mrz.DocumentNumber,
            NationalityCode = mrz.NationalityCode,
            BirthDate = mrz.BirthDate
        };

        // İsim MRZ'den eksik çıktıysa (ör. << ayıracı yanlış okundu) basılı "SOYAD, AD"
        // satırından tamamla — pasaportun görünen isim alanı MRZ'den daha temiz okunur.
        if (string.IsNullOrWhiteSpace(result.FirstName) || string.IsNullOrWhiteSpace(result.LastName))
        {
            var (pLast, pFirst) = TryParsePrintedName(fullText);
            if (string.IsNullOrWhiteSpace(result.LastName) && !string.IsNullOrWhiteSpace(pLast)) result.LastName = pLast;
            if (string.IsNullOrWhiteSpace(result.FirstName) && !string.IsNullOrWhiteSpace(pFirst)) result.FirstName = pFirst;
        }

        // Belge no MRZ'de kırpılmış/kısa olabilir (fotoğrafın MRZ kenarı kesik). Basılı
        // "Passport No" alanı daha güvenilir; MRZ değeri boşsa veya basılı no MRZ'yi son ek
        // olarak içeriyorsa (ör. basılı ZV30050, MRZ kırpık 0050) basılı no'yu kullan.
        var printedNo = TryParsePrintedPassportNo(fullText);
        if (!string.IsNullOrWhiteSpace(printedNo))
        {
            var mrzDoc = result.DocumentNumber ?? "";
            if (string.IsNullOrWhiteSpace(mrzDoc)
                || (printedNo.Length > mrzDoc.Length && printedNo.EndsWith(mrzDoc, StringComparison.OrdinalIgnoreCase)))
            {
                result.DocumentNumber = printedNo;
            }
        }

        var token = KbsCountryIcao.ToKbsToken(mrz.NationalityCode);
        if (token != null)
        {
            result.CountryCode = token;
            result.CountryName = KbsCountries.NameByCode(token);
        }

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(result.FirstName)) missing.Add("ad");
        if (string.IsNullOrWhiteSpace(result.LastName)) missing.Add("soyad");
        if (string.IsNullOrWhiteSpace(result.DocumentNumber)) missing.Add("belge no");
        if (result.BirthDate == null) missing.Add("doğum tarihi");
        if (token == null) missing.Add($"uyruk (kod: {mrz.NationalityCode ?? "?"})");

        if (missing.Count > 0)
            result.Warning = "Şu alanlar otomatik okunamadı, lütfen kontrol edin: " + string.Join(", ", missing) + ".";

        return result;
    }

    public async Task<(bool Ok, string? TcNumber, string? Error)> ExtractTcNumberAsync(
        byte[] fileBytes, string contentType, CancellationToken cancellationToken = default)
    {
        if (fileBytes is null || fileBytes.Length == 0)
            return (false, null, "Boş dosya yüklendi.");

        var (read, readerError) = await ReaderAsync(cancellationToken);
        if (read == null) return (false, null, readerError);

        try
        {
            var text = await ReadAndCountAsync(read, fileBytes, IsPdf(fileBytes, contentType), cancellationToken);
            var tc = TcKimlik.TryExtract(text);
            return tc != null ? (true, tc, null) : (false, null, TcNotFound);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogVisionError(ex, "TC OCR çağrısı");
            return (false, null, "Kimlik okunamadı (Google Vision hatası). Sorun sürerse platform yöneticisine bildirin.");
        }
    }

    private const string TcNotFound =
        "Geçerli bir T.C. kimlik numarası okunamadı. Kartın ön yüzünün net ve tam göründüğünden emin olun.";

    // Pasaportun görünen isim alanı "SURNAME, GIVEN NAMES" biçimindedir. MRZ isim ayıracı
    // yanlış okunduğunda bu satırdan isim çıkarılır (MRZ chevron'larından daha temiz).
    private static (string? Last, string? First) TryParsePrintedName(string? fullText)
    {
        if (string.IsNullOrWhiteSpace(fullText)) return (null, null);
        // Büyük harf soyad + virgül + büyük harf ad(lar). "Name/" öneki olabilir.
        var m = System.Text.RegularExpressions.Regex.Match(
            fullText,
            @"(?:NAME\s*[/:]?\s*)?\b([A-Z][A-Z'\-]{1,})\s*,\s*([A-Z][A-Z'\- ]{1,40})",
            System.Text.RegularExpressions.RegexOptions.None);
        if (!m.Success) return (null, null);
        return (TitleCase(m.Groups[1].Value), TitleCase(m.Groups[2].Value));
    }

    // Basılı "Passport No" alanından pasaport numarasını çıkarır (MRZ kırpıksa yedek).
    private static string? TryParsePrintedPassportNo(string? fullText)
    {
        if (string.IsNullOrWhiteSpace(fullText)) return null;
        var t = fullText.ToUpperInvariant();
        // Etiketli: "PASSPORT NO ... ZV30050"
        var m = System.Text.RegularExpressions.Regex.Match(t, @"PASSPORT\s*NO\b[^A-Z0-9]{0,8}([A-Z]{1,2}[0-9]{5,8})");
        if (m.Success) return m.Groups[1].Value;
        // Genel biçim: 1-2 harf + 5-8 rakam (ör. ZV30050) — MRZ dışı, tek geçen.
        m = System.Text.RegularExpressions.Regex.Match(t, @"\b([A-Z]{1,2}[0-9]{5,8})\b");
        if (m.Success) return m.Groups[1].Value;
        return null;
    }

    private static string? TitleCase(string raw)
    {
        var spaced = string.Join(' ', (raw ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (string.IsNullOrWhiteSpace(spaced)) return null;
        return System.Globalization.CultureInfo.GetCultureInfo("en-US").TextInfo.ToTitleCase(spaced.ToLowerInvariant());
    }

    private static PassportOcrResultDto Fail(string error) => new() { Success = false, Error = error };
}
