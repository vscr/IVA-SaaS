using System.Net;
using System.Text.RegularExpressions;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// İletişim haritası (<c>contact_map_url</c>). 25.09.2026: Panelde Google Maps'in verdiği
/// "Harita yerleştir" iframe kodu yapıştırılır.
/// </summary>
/// <remarks>
/// ⚠️ Yapıştırılan HTML <b>saklanmaz ve basılmaz</b> (depolanmış XSS riski). Koddan yalnızca
/// <c>src</c> alınır. Adres https olmalı, bir Google alan adında olmalı ve bir embed adresi
/// olmalı; yalnızca bu doğrulanmış adres kaydedilir. iframe'i ön yüz kendisi kurar.
/// </remarks>
public static partial class MapEmbed
{
    public const string SettingKey = "contact_map_url";

    public const string HowTo =
        "Google Maps'te işletmenizi açın → Paylaş → Harita yerleştir → HTML'yi kopyala, ardından buraya yapıştırın.";

    [GeneratedRegex(@"<iframe\b[^>]*?\bsrc\s*=\s*(?:""(?<src>[^""]*)""|'(?<src>[^']*)')", RegexOptions.IgnoreCase)]
    private static partial Regex IframeSrc();

    [GeneratedRegex(@"^(www\.|maps\.)?google\.com(\.tr)?$", RegexOptions.IgnoreCase)]
    private static partial Regex GoogleHost();

    [GeneratedRegex(@"!3d(-?\d+(?:\.\d+)?)")]
    private static partial Regex Latitude();

    [GeneratedRegex(@"!2d(-?\d+(?:\.\d+)?)")]
    private static partial Regex Longitude();

    /// <summary>
    /// Paneldeki girdiyi (iframe kodu veya embed adresi) kaydedilecek embed adresine çevirir.
    /// Boş girdi haritayı kaldırır (<paramref name="embedUrl"/> = null, sonuç true).
    /// </summary>
    public static bool TryNormalize(string? input, out string? embedUrl, out string? error)
    {
        embedUrl = null;
        error = null;

        var text = input?.Trim();
        if (string.IsNullOrEmpty(text))
            return true;

        string candidate;
        if (text.Contains("<iframe", StringComparison.OrdinalIgnoreCase))
        {
            var match = IframeSrc().Match(text);
            if (!match.Success)
            {
                error = "iframe kodunda harita adresi (src) bulunamadı. " + HowTo;
                return false;
            }
            // Google kodu &amp; ile gelir; adres olarak kaydedilmeden önce çözülür.
            candidate = WebUtility.HtmlDecode(match.Groups["src"].Value).Trim();
        }
        else if (text.Contains('<'))
        {
            error = "Yalnızca Google Maps iframe kodu kabul edilir. " + HowTo;
            return false;
        }
        else
        {
            candidate = text;
        }

        if (!IsEmbedUrl(candidate))
        {
            error = "Bu bir Google Maps yerleştirme (embed) adresi değil. Paylaşım bağlantıları " +
                    "(maps.app.goo.gl, /maps/place/…) haritada gösterilemez. " + HowTo;
            return false;
        }

        embedUrl = candidate;
        return true;
    }

    /// <summary>https, Google alan adı ve embed biçimi (<c>/maps/embed</c> veya <c>output=embed</c>).</summary>
    public static bool IsEmbedUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !uri.IsDefaultPort ||
            !GoogleHost().IsMatch(uri.Host))
        {
            return false;
        }

        return uri.AbsolutePath.StartsWith("/maps/embed", StringComparison.OrdinalIgnoreCase) ||
               (uri.AbsolutePath.StartsWith("/maps", StringComparison.OrdinalIgnoreCase) &&
                uri.Query.Contains("output=embed", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Ön yüzdeki iframe'in adresi. Kayıtlı değer geçerli bir embed adresiyse o; eski kurulumlarda
    /// kalmış embed olmayan bir değer varsa ve adres girilmişse adresten üretilen harita; yoksa null
    /// (harita basılmaz).
    /// </summary>
    public static string? EmbedUrlFor(string? stored, string? address)
    {
        if (string.IsNullOrWhiteSpace(stored)) return null;
        if (IsEmbedUrl(stored)) return stored.Trim();
        return string.IsNullOrWhiteSpace(address) ? null : AddressEmbedUrl(address, null);
    }

    /// <summary>
    /// Otel haritayı misafir sitesinde hiç göstermek istemiyorsa "true" (panel: İletişim Bilgileri → "Haritayı gösterme").
    /// Kurgusal ya da tarif edilemeyen adreste adresten üretilen harita yanlış yer gösterebilir.
    /// </summary>
    public const string DisabledKey = "contact_map_disabled";

    public static bool IsDisabled(string? value) =>
        string.Equals(value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>Misafir sitesindeki konum haritası: iframe adresi, "Haritada aç" adresi ve adresten mi üretildiği.</summary>
    public sealed record GuestMap(string EmbedUrl, string OpenUrl, bool FromAddress);

    /// <summary>
    /// İletişim ve Hakkımızda sayfalarının haritası (docs/GUEST_CONTACT_ABOUT.md §2). Sıra: panelde kayıtlı embed adresi →
    /// yoksa (boş ya da eski, embed olmayan değer) girilmiş adresten API anahtarsız Google Maps araması → ikisi de yoksa ya da
    /// otel haritayı kapattıysa <c>null</c> (bölüm basılmaz). <see cref="EmbedUrlFor"/> eski davranışıyla kalır.
    /// </summary>
    public static GuestMap? ForGuestSite(string? stored, string? address, bool disabled, string? lang = null)
    {
        if (disabled) return null;
        var addr = string.IsNullOrWhiteSpace(address) ? null : address.Trim();

        if (IsEmbedUrl(stored))
            return new GuestMap(stored!.Trim(), OpenUrlFor(stored, addr) ?? "https://www.google.com/maps", false);
        if (addr == null) return null;

        // Eski kurulumda kalmış paylaşım bağlantısı gezilebilir bir adres: "Haritada aç" onu açar.
        var open = string.IsNullOrWhiteSpace(stored) ? null : OpenUrlFor(stored, addr);
        return new GuestMap(AddressEmbedUrl(addr, lang), open ?? Search(addr), true);
    }

    public static GuestMap? ForGuestSite(IReadOnlyDictionary<string, string?> settings, string? lang) => ForGuestSite(
        settings.GetValueOrDefault(SettingKey), settings.GetValueOrDefault("contact_address"),
        IsDisabled(settings.GetValueOrDefault(DisabledKey)), lang);

    /// <summary>
    /// Adresten anahtarsız harita: <c>maps.google.com/maps?q=…&amp;output=embed</c> (Maps Embed API anahtarı gerekmez).
    /// <paramref name="lang"/> verilirse harita etiketleri o dilde (<c>hl</c>).
    /// </summary>
    public static string AddressEmbedUrl(string address, string? lang)
    {
        var hl = lang is { Length: 2 } && lang.All(char.IsAsciiLetterLower) ? "&hl=" + lang : "";
        return $"https://maps.google.com/maps?q={Uri.EscapeDataString(address.Trim())}{hl}&output=embed";
    }

    /// <summary>
    /// "Google Maps'te aç" bağlantısı. Embed adresi tarayıcıda doğrudan açılmaz ("must be used in
    /// an iframe" hatası), bu yüzden koordinat ya da arama sorgusundan gezilebilir bir adres kurulur.
    /// </summary>
    public static string? OpenUrlFor(string? stored, string? address)
    {
        if (string.IsNullOrWhiteSpace(stored)) return null;
        var value = stored.Trim();

        if (IsEmbedUrl(value))
        {
            var lat = Latitude().Match(value);
            var lng = Longitude().Match(value);
            if (lat.Success && lng.Success)
                return Search($"{lat.Groups[1].Value},{lng.Groups[1].Value}");

            var q = QueryValue(new Uri(value), "q");
            if (!string.IsNullOrWhiteSpace(q)) return Search(q);

            return string.IsNullOrWhiteSpace(address) ? "https://www.google.com/maps" : Search(address.Trim());
        }

        // Eski kurulumlarda paylaşım bağlantısı kayıtlı olabilir; o zaten gezilebilir bir adres.
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            return value;
        }

        return string.IsNullOrWhiteSpace(address) ? null : Search(address.Trim());
    }

    private static string Search(string query) =>
        $"https://www.google.com/maps/search/?api=1&query={Uri.EscapeDataString(query)}";

    private static string? QueryValue(Uri uri, string key)
    {
        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0 && string.Equals(part[..eq], key, StringComparison.OrdinalIgnoreCase))
                return Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
        }
        return null;
    }
}
