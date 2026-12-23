using System.Security.Cryptography;
using System.Text;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Rezervasyon formundaki koşul onayı (26.09.2026). Misafirin onayladığı yasal metinlerin
/// sürümü, gösterilen içeriklerden türetilir: metin değişince sürüm de değişir, böylece
/// rezervasyonda saklanan sürüm "misafir hangi metni onayladı" sorusunu yanıtlar.
/// </summary>
public static class LegalConsent
{
    public const int VersionMaxLength = 40;
    public const string NoDocuments = "none";

    /// <summary>
    /// Belgelerin (kimlik + içerik) sıralı özetinden sürüm: "v1-" + SHA-256'nın ilk 16 hanesi.
    /// Görünür belge yoksa <see cref="NoDocuments"/>.
    /// </summary>
    public static string Version(IEnumerable<(string Id, string Content)> documents)
    {
        var list = documents.ToList();
        if (list.Count == 0) return NoDocuments;

        var builder = new StringBuilder();
        foreach (var (id, content) in list)
        {
            // Satır sonu farkları (panelden CRLF, seed'den LF) sürümü değiştirmesin.
            builder.Append(id).Append('\u001f')
                   .Append((content ?? string.Empty).Replace("\r\n", "\n").Trim())
                   .Append('\u001e');
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return "v1-" + Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }
}
