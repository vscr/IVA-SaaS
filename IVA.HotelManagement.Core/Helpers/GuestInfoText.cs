using IVA.HotelManagement.Core.Interfaces;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// İletişim ve Hakkımızda sayfalarının yeni arayüz metinleri (docs/GUEST_CONTACT_ABOUT.md). Tek kaynak: seed
/// (LanguageSeedData, incremental) bu tablodan yazar, görünüm anahtar otelin çevirilerinde henüz yoksa bu tablodan okur.
/// Otelin çeviri ekranında değiştirdiği metin her zaman kazanır (çeviri satırı). Otel hakkında bilgi değil, genel metin.
/// </summary>
public static class GuestInfoText
{
    public static IReadOnlyDictionary<string, (string Tr, string En, string Ar)> Defaults { get; } =
        new Dictionary<string, (string, string, string)>(StringComparer.Ordinal)
        {
            ["contact.page_intro"] = ("Sorularınız, özel istekleriniz ya da rezervasyonunuz için bize dilediğiniz yoldan ulaşın.",
                "Get in touch any way you like for questions, special requests or your booking.",
                "تواصل معنا بالطريقة التي تناسبك لأي سؤال أو طلب خاص أو بخصوص حجزك."),
            ["contact.whatsapp"] = ("WhatsApp", "WhatsApp", "واتساب"),
            ["contact.stay_info"] = ("Konaklama bilgileri", "Stay information", "معلومات الإقامة"),
            ["contact.hours"] = ("İletişim saatleri", "Contact hours", "ساعات التواصل"),
            ["contact.directions"] = ("Nasıl gelinir", "Getting here", "كيفية الوصول"),
            ["contact.book_title"] = ("Konaklamanızı planlayın", "Plan your stay", "خطّط لإقامتك"),
            ["contact.book_text"] = ("Müsaitliği görün, rezervasyonunuzu birkaç adımda tamamlayın.",
                "Check availability and book in a few steps.", "اطّلع على التوفر وأكمل حجزك في خطوات قليلة."),
            ["contact.track_text"] = ("Rezervasyonunuz var mı?", "Already booked?", "هل لديك حجز؟"),
            ["contact.track_link"] = ("Rezervasyonumu sorgula", "Look up my reservation", "الاستعلام عن حجزي"),
            ["location.map_title"] = ("Konum haritası", "Location map", "خريطة الموقع"),
            ["about.facts_title"] = ("Bir bakışta", "At a glance", "لمحة سريعة"),
            ["about.fact_units"] = ("Konaklama", "Accommodation", "الإقامة"),
            ["about.amenities_title"] = ("Öne çıkan olanaklar", "Highlighted amenities", "أبرز المرافق"),
            ["about.cta_text"] = ("Sorunuz mu var? Bize yazın ya da hemen rezervasyon yapın.",
                "Have a question? Write to us or book right away.", "هل لديك سؤال؟ راسلنا أو احجز الآن."),
        };

    /// <summary>Otelin çevirisi; anahtar henüz yoksa ("[anahtar]") bu tablonun dil metni (bilinmeyen dilde Türkçe).</summary>
    public static string Get(ITranslator t, string key)
    {
        var value = t[key];
        if (value != $"[{key}]" && !string.IsNullOrWhiteSpace(value)) return value;
        if (!Defaults.TryGetValue(key, out var d)) return value;
        return t.Lang switch { "en" => d.En, "ar" => d.Ar, _ => d.Tr };
    }

    /// <summary>Konum başlığı: oda sayfasının anahtarı (<c>rooms.location</c>, P2), henüz yoksa dilin yedek metni.</summary>
    public static string LocationHeading(ITranslator t)
    {
        var value = t["rooms.location"];
        return value != "[rooms.location]" && !string.IsNullOrWhiteSpace(value)
            ? value
            : t.Lang switch { "en" => "Location", "ar" => "الموقع", _ => "Konum" };
    }
}
