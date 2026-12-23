using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace IVA.HotelManagement.Infrastructure.Services;

// Heritage KbsSoapClient (birebir): Jandarma KBS Tesis servisi; SOAP Fault ve HTTP hatası yüzeye taşınır, mesajlarda belge no ve 11 haneli sayılar gizlenir.
public sealed class KbsSoapClient : IKbsSoapClient
{
    public const string ServiceUrl = "https://vatandas.jandarma.gov.tr/KBS_Tesis_Servis/SrvShsYtkTml.svc";
    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace Service = "http://tempuri.org/";
    private static readonly XNamespace Contract = "http://schemas.datacontract.org/2004/07/KBS_Tesis_Servis";
    private readonly HttpClient _httpClient;
    private readonly ILogger<KbsSoapClient> _logger;

    public KbsSoapClient(HttpClient httpClient, ILogger<KbsSoapClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public Task<KbsServiceResult> SendEntryAsync(
        long authorizedIdentity, long facilityCode, string password, ReservationGuest guest,
        string documentNumber, string roomNumber, DateTime entryAt, CancellationToken cancellationToken = default)
    {
        var isPassport = guest.DocumentType == GuestDocumentType.Passport;
        var operation = isPassport ? "MusteriYabanciGiris" : "MusteriKimlikNoGiris";
        var data = BuildEntryData(guest, documentNumber, roomNumber, entryAt, isPassport);
        return SendAsync(operation, authorizedIdentity, facilityCode, password, data, documentNumber, cancellationToken);
    }

    // 19.07.2026: KBS güncelleme — hatalı girilen konaklayan bilgisini düzeltmek için.
    // ⚠️ Operasyon adı (MusteriKimlikNoGuncelle/MusteriYabanciGuncelle) ve alan yapısı,
    // servis sözleşmesindeki "GuncellemeBasarisiz" hata koduna ve standart KBS Tesis
    // servisine dayanır; WSDL erişimi olmadığından gerçek KBS ortamında teyit edilmelidir.
    // Güncelleme, giriş kaydını belge no ile bularak aynı alanlarla düzeltir.
    public Task<KbsServiceResult> SendUpdateAsync(
        long authorizedIdentity, long facilityCode, string password, ReservationGuest guest,
        string documentNumber, string roomNumber, DateTime entryAt, CancellationToken cancellationToken = default)
    {
        var isPassport = guest.DocumentType == GuestDocumentType.Passport;
        var operation = isPassport ? "MusteriYabanciGuncelle" : "MusteriKimlikNoGuncelle";
        var data = BuildEntryData(guest, documentNumber, roomNumber, entryAt, isPassport);
        return SendAsync(operation, authorizedIdentity, facilityCode, password, data, documentNumber, cancellationToken);
    }

    // Giriş ve güncelleme aynı konaklayan alan yapısını kullanır.
    private static XElement BuildEntryData(
        ReservationGuest guest, string documentNumber, string roomNumber, DateTime entryAt, bool isPassport) =>
        isPassport
            ? new XElement(Service + "musteri",
                new XAttribute(XNamespace.Xmlns + "a", Contract),
                new XElement(Contract + "ADI", guest.FirstName),
                new XElement(Contract + "BELGENO", documentNumber),
                new XElement(Contract + "DOGUMTARIHI", ToKbsDate(guest.BirthDate!.Value)),
                new XElement(Contract + "GRSTRH", ToKbsDate(entryAt)),
                new XElement(Contract + "ILERITARIHLI", "false"),
                new XElement(Contract + "KULLANIMSEKLI", "KONAKLAMA"),
                new XElement(Contract + "ODANO", roomNumber),
                OptionalElement("PLKNO", guest.VehiclePlate),
                new XElement(Contract + "SOYADI", guest.LastName),
                OptionalElement("TELNO", guest.Phone),
                new XElement(Contract + "ULKKOD", KbsCountries.ToUlkkod(guest.CountryCode)))
            : new XElement(Service + "musteri",
                new XAttribute(XNamespace.Xmlns + "a", Contract),
                new XElement(Contract + "GRSTRH", ToKbsDate(entryAt)),
                new XElement(Contract + "ILERITARIHLI", "false"),
                new XElement(Contract + "KIMLIKNO", documentNumber),
                new XElement(Contract + "KULLANIMSEKLI", "KONAKLAMA"),
                new XElement(Contract + "ODANO", roomNumber),
                OptionalElement("PLKNO", guest.VehiclePlate),
                OptionalElement("TELNO", guest.Phone),
                new XElement(Contract + "ULKKOD", guest.DocumentType == GuestDocumentType.TurkishIdentity
                    ? "TURKIYE"
                    : KbsCountries.ToUlkkod(guest.CountryCode)));

    public Task<KbsServiceResult> SendExitAsync(
        long authorizedIdentity, long facilityCode, string password, ReservationGuest guest,
        string documentNumber, DateTime exitAt, CancellationToken cancellationToken = default)
    {
        var isPassport = guest.DocumentType == GuestDocumentType.Passport;
        var operation = isPassport ? "MusteriYabanciCikis" : "MusteriKimlikNoCikis";
        var data = isPassport
            ? new XElement(Service + "musteri",
                new XAttribute(XNamespace.Xmlns + "a", Contract),
                new XElement(Contract + "BELGENO", documentNumber),
                new XElement(Contract + "CKSTIP", "TESISTENCIKIS"),
                new XElement(Contract + "CKSTRH", ToKbsDate(exitAt)))
            : new XElement(Service + "musteri",
                new XAttribute(XNamespace.Xmlns + "a", Contract),
                new XElement(Contract + "CKSTIP", "TESISTENCIKIS"),
                new XElement(Contract + "CKSTRH", ToKbsDate(exitAt)),
                new XElement(Contract + "KIMLIKNO", documentNumber));

        return SendAsync(operation, authorizedIdentity, facilityCode, password, data, documentNumber, cancellationToken);
    }

    private async Task<KbsServiceResult> SendAsync(
        string operation, long authorizedIdentity, long facilityCode, string password,
        XElement data, string documentNumber, CancellationToken cancellationToken)
    {
        var envelope = new XDocument(
            new XElement(Soap + "Envelope",
                new XAttribute(XNamespace.Xmlns + "s", Soap),
                new XElement(Soap + "Body",
                    new XElement(Service + operation,
                        new XElement(Service + "KullaniciTC", authorizedIdentity),
                        new XElement(Service + "TssKod", facilityCode),
                        new XElement(Service + "Sifre", password),
                        data))));

        using var request = new HttpRequestMessage(HttpMethod.Post, ServiceUrl);
        request.Headers.Add("SOAPAction", $"\"http://tempuri.org/ISrvShsYtkTml/{operation}\"");
        request.Content = new StringContent(envelope.ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "text/xml");
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("text/xml") { CharSet = "utf-8" };

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var xml = await response.Content.ReadAsStringAsync(cancellationToken);

        // WCF/SOAP servisleri iş hatalarını da (yetki, hatalı zarf, TssKod/Şifre) çoğu zaman
        // HTTP 500 + gövdede SOAP Fault olarak döndürür. Gövdeyi atmak yerine Fault'u çıkarıp
        // yüzeye taşıyoruz; aksi halde admin sadece anlamsız "HTTP 500" görür.
        XDocument? result = null;
        try { result = XDocument.Parse(xml); } catch { /* gövde XML değil (proxy/HTML hata sayfası) */ }

        var fault = result?.Descendants().FirstOrDefault(e => e.Name.LocalName == "Fault");
        if (fault != null)
        {
            var reason = fault.Descendants().FirstOrDefault(e =>
                e.Name.LocalName is "faultstring" or "Text" or "Reason")?.Value;
            _logger.LogWarning("KBS SOAP Fault. Operation={Operation}, Status={Status}, Fault={Fault}",
                operation, (int)response.StatusCode, SanitizeMessage(reason, false, documentNumber));
            return new(false, null, string.IsNullOrWhiteSpace(reason)
                ? "KBS servis çağrısını işleyemedi."
                : $"KBS hatası: {SanitizeMessage(reason, false, documentNumber)}");
        }

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("KBS HTTP {Status}. Operation={Operation}, Body={Body}",
                (int)response.StatusCode, operation,
                SanitizeMessage(xml, false, documentNumber));
            return new(false, null, $"KBS HTTP {(int)response.StatusCode} hatası döndürdü.");
        }

        if (result == null)
            return new(false, null, "KBS geçersiz bir servis yanıtı döndürdü.");

        var successText = result.Descendants().FirstOrDefault(e => e.Name.LocalName == "Basarili")?.Value;
        var message = result.Descendants().FirstOrDefault(e => e.Name.LocalName == "Mesaj")?.Value;
        var errorText = result.Descendants().FirstOrDefault(e => e.Name.LocalName == "HataKodu")?.Value;
        var success = bool.TryParse(successText, out var parsedSuccess) && parsedSuccess;
        var code = ParseErrorCode(errorText, success);
        return new(success && code == 100, code, SanitizeMessage(message, success, documentNumber));
    }

    private static XElement? OptionalElement(string name, string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : new XElement(Contract + name, value);

    private static string ToKbsDate(DateTime value) =>
        value.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);

    private static int? ParseErrorCode(string? value, bool success)
    {
        if (int.TryParse(value, out var numeric)) return numeric;
        return value switch
        {
            "Basarili" => 100,
            "KayitBulunamadi" => 101,
            "YeniKayitBasarisiz" => 102,
            "GuncellemeBasarisiz" => 103,
            "SilmeBasarisiz" => 104,
            "VTHatasi" => 105,
            "GenelHata" => 106,
            "GirdiHatasi" => 107,
            "YetkiHatasi" => 108,
            _ => success ? 100 : null
        };
    }

    private static string SanitizeMessage(string? message, bool success, string documentNumber)
    {
        if (string.IsNullOrWhiteSpace(message))
            return success ? "Başarılı" : "KBS işlemi başarısız.";
        var normalized = string.Join(' ', message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        normalized = normalized.Replace(documentNumber, "[GİZLENDİ]", StringComparison.OrdinalIgnoreCase);
        normalized = Regex.Replace(normalized, @"(?<!\d)\d{11}(?!\d)", "[GİZLENDİ]");
        return normalized[..Math.Min(500, normalized.Length)];
    }
}
