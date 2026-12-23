namespace IVA.HotelManagement.Core.Helpers;

// Yasal sayfaların varsayılan taslakları (Gizlilik, Mesafeli Satış, İptal-İade) — Heritage'dan, her tenant için.
// Belgeler CMS sayfasıdır (Page.LegalDocument); sayfanın metni panelde BOŞ bırakılırsa misafire bu taslak,
// otelin güncel iletişim/şirket ve iptal ayarlarıyla doldurularak basılır: ayar değişince metin kendiliğinden
// güncellenir. Panelde elle metin girilirse o metin esas alınır.
//
// SaaS uyarlaması: iptal metni Heritage'daki gibi İptal ve Ön Ödeme ekranının otel geneli ayarlarına
// (CancellationPolicySettings: gün, ön ödeme gecesi, grup, no-show, ek not) bağlıdır. Ödeme kuruluşu adı
// Heritage'daki gibi aktif sağlayıcıdan gelir; hedefte sağlayıcı site ayarı değil otelin ödeme yapılandırmasıdır
// (PaymentSettings.ActiveProvider), çağıran onu PaymentProviderKey ile sözlüğe ekler. SaaS farkı: online ödeme
// kapalı otelde sağlayıcı adı basılmaz, genel ifade kalır.
//
// ⚠️ Bunlar başlangıç taslağıdır — nihai metinler hukukçu kontrolünden geçirilmelidir. Sözleşmeler Türk hukukuna
// tabidir; EN/AR metinler bilgilendirme amaçlı çeviridir ve başlarında Türkçe metnin esas olduğu yazar.
// Türkçe taslağı değiştirirsen EN/AR karşılıklarını da aynı anlamda güncelle.
public static class LegalDrafts
{
    public const string Privacy = "privacy";
    public const string DistanceSales = "distance_sales";
    public const string CancellationRefund = "cancellation_refund";

    /// <summary>Otelin aktif ödeme sağlayıcısı (PaymentSettings.ActiveProvider); site ayarı değildir, çağıran ekler.</summary>
    public const string PaymentProviderKey = "payment_active_provider";
    public const string ProviderIyzico = "Iyzico";

    /// <summary>Belge türleri, panelde ve altbilgide gösterim sırasıyla.</summary>
    public static readonly IReadOnlyList<string> Documents = [Privacy, DistanceSales, CancellationRefund];

    /// <summary>Taslağı bulunan diller. Diğer dillerde metin girilmemişse Türkçe gösterilir.</summary>
    public static readonly IReadOnlyList<string> Languages = ["tr", "en", "ar"];

    public static bool IsKnown(string? document) => document != null && Documents.Contains(document);

    public static bool Has(string? lang) =>
        Languages.Contains(Normalize(lang));

    /// <summary>Panelden "taslak oluştur" ile açılan sayfanın önerilen adresi.</summary>
    public static string DefaultSlug(string document) => document switch
    {
        Privacy => "gizlilik-politikasi",
        DistanceSales => "mesafeli-satis-sozlesmesi",
        CancellationRefund => "iptal-ve-iade-sartlari",
        _ => throw new ArgumentOutOfRangeException(nameof(document), document, "Bilinmeyen yasal belge.")
    };

    /// <summary>Belgenin dildeki başlığı (taslak dili yoksa Türkçe).</summary>
    public static string Title(string document, string? lang) => (document, Normalize(lang)) switch
    {
        (Privacy, "en") => "Privacy Policy",
        (Privacy, "ar") => "سياسة الخصوصية",
        (Privacy, _) => "Gizlilik Politikası",
        (DistanceSales, "en") => "Distance Sales Agreement",
        (DistanceSales, "ar") => "اتفاقية البيع عن بُعد",
        (DistanceSales, _) => "Mesafeli Satış Sözleşmesi",
        (CancellationRefund, "en") => "Cancellation & Refund Terms",
        (CancellationRefund, "ar") => "شروط الإلغاء والاسترداد",
        (CancellationRefund, _) => "İptal ve İade Şartları",
        _ => throw new ArgumentOutOfRangeException(nameof(document), document, "Bilinmeyen yasal belge.")
    };

    /// <summary>Belgenin verilen dildeki taslağı; o dilde taslak yoksa null.</summary>
    public static string? Build(string document, IReadOnlyDictionary<string, string?> settings, string? lang)
    {
        var l = Normalize(lang);
        if (!Has(l)) return null;
        return document switch
        {
            Privacy => BuildPrivacy(settings, l),
            DistanceSales => BuildDistanceSales(settings, l),
            CancellationRefund => BuildCancellationRefund(settings, l),
            _ => throw new ArgumentOutOfRangeException(nameof(document), document, "Bilinmeyen yasal belge.")
        };
    }

    private static string Normalize(string? lang) =>
        string.IsNullOrWhiteSpace(lang) ? "tr" : lang.Trim().ToLowerInvariant();

    // ===== Ortak parçalar =====

    private static string? Setting(IReadOnlyDictionary<string, string?> s, string key)
    {
        var value = s.GetValueOrDefault(key);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string V(IReadOnlyDictionary<string, string?> s, string key, string fallback = "—")
        => Setting(s, key) ?? fallback;

    // Ödeme kuruluşu adı aktif sağlayıcıya göre — sağlayıcı değişince metin elle düzeltilmez.
    private static string PaymentProvider(IReadOnlyDictionary<string, string?> s, string lang) =>
        s.GetValueOrDefault("payment_online_enabled") == "true"
        && string.Equals(Setting(s, PaymentProviderKey), ProviderIyzico, StringComparison.OrdinalIgnoreCase)
            ? "iyzico Ödeme Hizmetleri A.Ş."
            : lang switch { "en" => "a licensed payment institution", "ar" => "مؤسسة دفع مرخّصة", _ => "lisanslı ödeme kuruluşu" };

    // Ticari ünvan girilmemişse site adı; MERSİS/KEP/sicil girilmemişse satır hiç basılmaz.
    private static string CompanyBlock(IReadOnlyDictionary<string, string?> s, string lang)
    {
        var title = Setting(s, "legal_company_title") ?? V(s, "site_name");
        string?[] lines = lang switch
        {
            "en" =>
            [
                $"Trade Name: {title}",
                $"Address: {V(s, "contact_address")}",
                $"Phone: {V(s, "contact_phone")}",
                $"E-mail: {V(s, "contact_email")}",
                Optional(s, "legal_mersis", "MERSIS No: "),
                Optional(s, "legal_kep", "Registered E-mail (KEP): "),
                Optional(s, "legal_trade_registry", "Trade Registry / Chamber: ")
            ],
            "ar" =>
            [
                $"الاسم التجاري: {title}",
                $"العنوان: {V(s, "contact_address")}",
                $"الهاتف: {V(s, "contact_phone")}",
                $"البريد الإلكتروني: {V(s, "contact_email")}",
                Optional(s, "legal_mersis", "رقم MERSIS: "),
                Optional(s, "legal_kep", "البريد الإلكتروني المسجّل (KEP): "),
                Optional(s, "legal_trade_registry", "السجل التجاري / الغرفة: ")
            ],
            _ =>
            [
                $"Ticari Ünvan: {title}",
                $"Adres: {V(s, "contact_address")}",
                $"Telefon: {V(s, "contact_phone")}",
                $"E-posta: {V(s, "contact_email")}",
                Optional(s, "legal_mersis", "MERSİS No: "),
                Optional(s, "legal_kep", "KEP Adresi: "),
                Optional(s, "legal_trade_registry", "Ticaret Sicil / Oda: ")
            ]
        };
        return string.Join("\n", lines.Where(line => line != null));
    }

    private static string? Optional(IReadOnlyDictionary<string, string?> s, string key, string label) =>
        Setting(s, key) is { } value ? label + value : null;


    // Çeviri metinlerin başındaki not: Türkçe metin esastır.
    private static string TranslationNote(string lang) => lang switch
    {
        "en" => "This English text is a translation provided for information purposes. In case of any discrepancy, the Turkish text prevails.\n\n",
        "ar" => "هذا النص ترجمة مقدَّمة لأغراض إعلامية. وفي حال وجود أي اختلاف، يُعتمد النص التركي.\n\n",
        _ => ""
    };

    // ===== Gizlilik Politikası =====

    private static string BuildPrivacy(IReadOnlyDictionary<string, string?> s, string lang)
    {
        var provider = PaymentProvider(s, lang);
        var company = CompanyBlock(s, lang);
        return TranslationNote(lang) + lang switch
        {
            "en" =>
$@"## 1. Data Controller

{company}

This Privacy Policy is provided under the Turkish Personal Data Protection Law No. 6698 (""KVKK"") to inform you about the personal data processed during reservation and communication processes carried out through our website.

## 2. Personal Data Processed

During the reservation process, your name and surname, phone number, e-mail address and identity number (Turkish ID number for Turkish citizens, passport number for other guests) are processed; during the payment process, transaction details are processed through the contracted payment institution. Your card details are not stored on our website; payments are processed through the secure payment infrastructure provided by {provider}.

## 3. Purposes and Legal Basis of Processing

Your personal data is processed to create and perform the accommodation reservation (establishment/performance of a contract), to fulfil legal obligations (including identity notification legislation) and to communicate with you.

## 4. Transfers

Your data may be transferred to the contracted payment institution ({provider}) for payment transactions, to the e-mail service provider for e-mail notifications and, where required by law, to the competent authorities.

## 5. Retention Period

Reservation records are kept for the limitation and retention periods set out in the applicable legislation; at the end of these periods they are deleted or anonymised.

## 6. Your Rights

You may exercise your rights under Article 11 of the KVKK (requesting information, rectification, erasure, etc.) by contacting us at the contact details above.",
            "ar" =>
$@"## 1. المسؤول عن البيانات

{company}

تهدف سياسة الخصوصية هذه، في إطار قانون حماية البيانات الشخصية التركي رقم 6698 (""KVKK"")، إلى إعلامكم بالبيانات الشخصية التي تتم معالجتها خلال عمليات الحجز والتواصل التي تتم عبر موقعنا الإلكتروني.

## 2. البيانات الشخصية التي تتم معالجتها

خلال عملية الحجز تتم معالجة الاسم واللقب ورقم الهاتف وعنوان البريد الإلكتروني ورقم الهوية (رقم الهوية التركية للمواطنين الأتراك، ورقم جواز السفر للضيوف الآخرين)؛ وخلال عملية الدفع تتم معالجة بيانات المعاملة عبر مؤسسة الدفع المتعاقد معها. لا يتم تخزين بيانات بطاقتكم على موقعنا؛ وتتم عمليات الدفع عبر البنية التحتية الآمنة للدفع التي يوفرها {provider}.

## 3. أغراض المعالجة وأساسها القانوني

تتم معالجة بياناتكم الشخصية لغرض إنشاء حجز الإقامة وتنفيذه (إبرام العقد وتنفيذه)، والوفاء بالالتزامات القانونية (بما في ذلك تشريعات الإبلاغ عن الهوية)، والتواصل معكم.

## 4. نقل البيانات

يجوز نقل بياناتكم إلى مؤسسة الدفع المتعاقد معها ({provider}) لعمليات الدفع، وإلى مزوّد خدمة البريد الإلكتروني لإشعارات البريد الإلكتروني، وإلى الجهات المختصة عند وجود التزام قانوني.

## 5. مدة الاحتفاظ

يُحتفظ بسجلات الحجز طوال مدد التقادم والاحتفاظ المنصوص عليها في التشريعات ذات الصلة؛ وفي نهاية هذه المدد تُحذف أو تُجعل مجهولة الهوية.

## 6. حقوقكم

يمكنكم ممارسة حقوقكم المنصوص عليها في المادة 11 من قانون KVKK (طلب المعلومات، والتصحيح، والحذف وغيرها) بالتواصل معنا عبر بيانات الاتصال المذكورة أعلاه.",
            _ =>
$@"## 1. Veri Sorumlusu

{company}

Bu Gizlilik Politikası, 6698 sayılı Kişisel Verilerin Korunması Kanunu (""KVKK"") kapsamında, web sitemiz üzerinden yapılan rezervasyon ve iletişim süreçlerinde işlenen kişisel verilere ilişkin aydınlatma amacı taşır.

## 2. İşlenen Kişisel Veriler

Rezervasyon sürecinde ad-soyad, telefon numarası, e-posta adresi ve kimlik numarası (T.C. vatandaşları için T.C. kimlik numarası, diğer misafirler için pasaport numarası); ödeme sürecinde ise anlaşmalı ödeme kuruluşu aracılığıyla işlem bilgileri işlenir. Kart bilgileriniz sitemizde saklanmaz; ödeme işlemleri, {provider} tarafından sağlanan güvenli ödeme altyapısı üzerinden gerçekleştirilir.

## 3. İşleme Amaçları ve Hukuki Sebep

Kişisel verileriniz; konaklama rezervasyonunun oluşturulması ve ifası (sözleşmenin kurulması/ifası), yasal yükümlülüklerin yerine getirilmesi (kimlik bildirimi mevzuatı dahil) ve tarafınızla iletişim kurulması amaçlarıyla işlenir.

## 4. Aktarım

Verileriniz; ödeme işlemleri için anlaşmalı ödeme kuruluşuna ({provider}), e-posta bildirimleri için e-posta hizmet sağlayıcısına ve yasal zorunluluk halinde yetkili kurumlara aktarılabilir.

## 5. Saklama Süresi

Rezervasyon kayıtları, ilgili mevzuattaki zamanaşımı ve saklama süreleri boyunca saklanır; sürelerin sonunda silinir veya anonim hale getirilir.

## 6. Haklarınız

KVKK'nın 11. maddesi kapsamındaki haklarınızı (bilgi talep etme, düzeltme, silme vb.) yukarıdaki iletişim adreslerinden bize başvurarak kullanabilirsiniz."
        };
    }

    // ===== Mesafeli Satış Sözleşmesi =====

    private static string BuildDistanceSales(IReadOnlyDictionary<string, string?> s, string lang)
    {
        var provider = PaymentProvider(s, lang);
        var company = CompanyBlock(s, lang);
        return TranslationNote(lang) + lang switch
        {
            "en" =>
$@"## 1. Parties

**SELLER (Service Provider):**
{company}

**BUYER:** The guest whose details are given in the reservation form.

## 2. Subject

This agreement sets out the rights and obligations of the parties, in accordance with the Turkish Consumer Protection Law No. 6502 and the Distance Contracts Regulation, regarding the sale and performance of the accommodation service whose features and price are stated on the SELLER's website and which the BUYER has reserved electronically through that website.

## 3. Features of the Service and Price

The room, check-in and check-out dates, number of guests and total price (taxes included, TRY) are stated in the reservation form, on the reservation confirmation page and in the confirmation e-mail.

## 4. Payment

Payment is made by credit card (through the secure payment infrastructure of {provider}), by bank transfer or by other methods stated on the website. Credit card details are not stored by the SELLER.

## 5. Right of Withdrawal and Cancellation

Pursuant to Article 15/g of the Distance Contracts Regulation, **the right of withdrawal cannot be exercised for contracts concerning accommodation services that must be provided on a specific date or within a specific period.** Nevertheless, for the sake of guest satisfaction, the SELLER offers cancellation and refunds under the conditions stated on the Cancellation and Refund Policy page.

## 6. Disputes

Disputes arising from this agreement shall be settled by the Consumer Arbitration Committees and Consumer Courts at the BUYER's place of residence, within the monetary limits announced by the Ministry of Trade.

## 7. Entry into Force

By completing the reservation on the website, the BUYER is deemed to have accepted all terms of this agreement.",
            "ar" =>
$@"## 1. الأطراف

**البائع (مقدّم الخدمة):**
{company}

**المشتري:** الضيف الوارد بياناته في نموذج الحجز.

## 2. الموضوع

تنظّم هذه الاتفاقية حقوق الطرفين والتزاماتهما، وفقاً لأحكام قانون حماية المستهلك التركي رقم 6502 ولائحة العقود عن بُعد، فيما يتعلق ببيع وتنفيذ خدمة الإقامة المبيّنة خصائصها وسعرها على الموقع الإلكتروني للبائع، والتي حجزها المشتري إلكترونياً عبر هذا الموقع.

## 3. خصائص الخدمة والسعر

الغرفة التي ستتم فيها الإقامة، وتاريخا الوصول والمغادرة، وعدد الأشخاص، والسعر الإجمالي (شاملاً الضرائب، بالليرة التركية) مبيّنة في نموذج الحجز وفي صفحة تأكيد الحجز وفي رسالة التأكيد بالبريد الإلكتروني.

## 4. الدفع

يتم الدفع بالبطاقة الائتمانية (عبر البنية التحتية الآمنة للدفع لدى {provider})، أو بالحوالة المصرفية، أو بالطرق الأخرى المبيّنة على الموقع. لا يحتفظ البائع ببيانات البطاقة الائتمانية.

## 5. حق العدول والإلغاء

وفقاً للمادة 15/ز من لائحة العقود عن بُعد، **لا يجوز استخدام حق العدول في العقود المتعلقة بخدمات الإقامة التي يجب تقديمها في تاريخ أو فترة محددة.** ومع ذلك، يتيح البائع، حرصاً على رضا الضيوف، إمكانية الإلغاء والاسترداد وفق الشروط المبيّنة في صفحة شروط الإلغاء والاسترداد.

## 6. النزاعات

تختص بالنزاعات الناشئة عن هذه الاتفاقية هيئاتُ التحكيم الخاصة بالمستهلك ومحاكمُ المستهلك في محل إقامة المشتري، ضمن الحدود المالية التي تعلنها وزارة التجارة.

## 7. السريان

يُعدّ المشتري قد قبل جميع شروط هذه الاتفاقية عند إتمامه الحجز عبر الموقع.",
            _ =>
$@"## 1. Taraflar

**SATICI (Hizmet Sağlayıcı):**
{company}

**ALICI:** Rezervasyon formunda bilgileri yer alan misafir.

## 2. Konu

İşbu sözleşme, ALICI'nın SATICI'ya ait web sitesi üzerinden elektronik ortamda rezervasyonunu yaptığı, sitede nitelikleri ve fiyatı belirtilen konaklama hizmetinin satışı ve ifası ile ilgili olarak 6502 sayılı Tüketicinin Korunması Hakkında Kanun ve Mesafeli Sözleşmeler Yönetmeliği hükümleri gereğince tarafların hak ve yükümlülüklerini düzenler.

## 3. Hizmetin Nitelikleri ve Fiyat

Konaklamanın yapılacağı oda, giriş-çıkış tarihleri, kişi sayısı ve toplam fiyat (vergiler dahil, TL) rezervasyon formunda ve rezervasyon onay sayfası ile onay e-postasında belirtilmiştir.

## 4. Ödeme

Ödeme; kredi kartı ({provider} güvenli ödeme altyapısı üzerinden), banka havalesi veya sitede belirtilen diğer yöntemlerle yapılır. Kredi kartı bilgileri SATICI tarafından saklanmaz.

## 5. Cayma Hakkı ve İptal

Mesafeli Sözleşmeler Yönetmeliği'nin 15/g maddesi uyarınca, **belirli bir tarihte veya dönemde yapılması gereken konaklama hizmetlerine ilişkin sözleşmelerde cayma hakkı kullanılamaz.** Bununla birlikte SATICI, misafir memnuniyeti amacıyla İptal ve İade Şartları sayfasında belirtilen koşullarda iptal ve iade imkânı tanır.

## 6. Uyuşmazlık

İşbu sözleşmeden doğan uyuşmazlıklarda, Ticaret Bakanlığı'nca ilan edilen parasal sınırlar dahilinde ALICI'nın yerleşim yerindeki Tüketici Hakem Heyetleri ve Tüketici Mahkemeleri yetkilidir.

## 7. Yürürlük

ALICI, site üzerinden rezervasyonu tamamladığında işbu sözleşmenin tüm koşullarını kabul etmiş sayılır."
        };
    }

    // ===== İptal ve İade Şartları =====
    // Heritage: iptal koşulu gün cinsinden ve sezon bazlı; değerler İptal ve Ön Ödeme ekranının otel geneli
    // ayarlarından (CancellationPolicySettings) — rezervasyon adımında gösterilen koşulla bu metin çelişemez.
    // 0 gün = giriş gününe kadar ücretsiz iptal (CancellationPolicyResolver ile aynı anlam). Panelde metin BOŞ
    // bırakılmalı ki bu dinamik taslak kullanılsın. Otelin ek notu (dil karşılığı yoksa Türkçe) "Ek Koşullar"dır.

    private static string BuildCancellationRefund(IReadOnlyDictionary<string, string?> s, string lang)
    {
        var freeDays = CancellationPolicySettings.DefaultFreeDays(s);
        var prepaymentNights = CancellationPolicySettings.DefaultPrepaymentNights(s);
        var group = CancellationPolicySettings.Group(s);
        var hasCompensation = group.PartialRefundDays > 0 && !string.IsNullOrWhiteSpace(group.CompensationText);
        var note = CancellationPolicySettings.ExtraNote(s, lang);
        var company = CompanyBlock(s, lang);

        // Telefon koda gömülü değildir: contact_phone ayarı boşsa cümleden tamamen çıkar.
        var phone = Setting(s, "contact_phone");

        if (lang == "en")
        {
            var terms = freeDays > 0
                ? $"- You may cancel your reservation **free of charge up to {freeDays} days before the check-in date**; the full amount you paid is refunded.\n"
                  + $"- No refund is made for cancellations made less than {freeDays} days before the check-in date."
                : "- You may cancel your reservation **free of charge until the check-in day**; the full amount you paid is refunded.";
            var prepaymentLine = prepaymentNights > 0
                ? $"\n- To confirm the reservation, **a prepayment equal to {prepaymentNights} night(s) of accommodation** is collected."
                : "";
            var groupLine = group.Threshold > 0
                ? $"\n- For group reservations of **{group.Threshold} or more guests**, the free cancellation period is **{group.FreeCancellationDays} days**."
                  + (hasCompensation
                     ? $" For cancellations made less than {group.PartialRefundDays} days before check-in, compensation of {group.CompensationText} is charged."
                     : "")
                : "";
            var noShowLine = group.NoShowMaxNights > 0
                ? $"\n- In case of a no-show, a charge of at most **{group.NoShowMaxNights} night(s)** is collected."
                : "\n- No refund is made in case of a no-show.";
            var phoneClause = phone != null ? $", by phone ({phone})" : "";
            var extra = note != null ? $"\n\n## 5. Additional Terms\n\n{note}" : "";
            var contactNo = extra.Length > 0 ? 6 : 5;

            return TranslationNote(lang) +
$@"## 1. Cancellation Terms

{terms}{prepaymentLine}{groupLine}{noShowLine}
- In peak seasons the cancellation period and prepayment amount may differ; **the exact terms applied to your reservation are shown in the reservation step once you select your dates** and are saved on your confirmation page.
- If you check out early after your stay has started, no refund is made for the remaining nights.
- You can send your cancellation request through the **reservation tracking page** in your confirmation e-mail{phoneClause} or by e-mail.

## 2. Refund Terms

- For cancellations made within the free cancellation period, the refund is made **by the same method used for payment**.
- **Credit/debit card payments:** The refund is made to the same card. Depending on your bank, it may take 1-7 business days for the amount to appear on your card. Payments made in foreign currency are refunded in the currency collected.
- **Bank transfer/EFT payments:** The refund is made within 5 business days at the latest to the IBAN you provide.
- For reservations confirmed with a prepayment (deposit), the refund terms apply to the prepaid amount under the same rules.

## 3. Date Changes

Subject to availability, you may request a date change within the free cancellation period. Any price difference for the new dates is charged or refunded separately.

## 4. Important Information

- Accommodation services fall within the **exception to the right of withdrawal** under Article 15/1-g of the Distance Contracts Regulation; the cancellation and refund terms above are offered as our guest satisfaction policy.
- In cases of force majeure (natural disaster, epidemic, official restrictions, etc.), free date changes or full refund options are offered.
- If the reservation has to be cancelled for a reason attributable to the property, you will be offered equivalent alternative accommodation or a full refund of the amount paid.{extra}

## {contactNo}. Contact

{company}";
        }

        if (lang == "ar")
        {
            var terms = freeDays > 0
                ? $"- يمكنكم إلغاء حجزكم **مجاناً حتى {freeDays} يوماً قبل تاريخ الوصول**، ويُسترد المبلغ المدفوع بالكامل.\n"
                  + $"- لا يتم أي استرداد في حالات الإلغاء قبل أقل من {freeDays} يوماً من تاريخ الوصول."
                : "- يمكنكم إلغاء حجزكم **مجاناً حتى يوم الوصول**، ويُسترد المبلغ المدفوع بالكامل.";
            var prepaymentLine = prepaymentNights > 0
                ? $"\n- لتأكيد الحجز يُحصَّل **دفع مسبق يعادل قيمة {prepaymentNights} ليلة من الإقامة**."
                : "";
            var groupLine = group.Threshold > 0
                ? $"\n- في حجوزات المجموعات المكوّنة من **{group.Threshold} أشخاص فأكثر** تكون مدة الإلغاء المجاني **{group.FreeCancellationDays} يوماً**."
                  + (hasCompensation
                     ? $" وفي حالات الإلغاء قبل أقل من {group.PartialRefundDays} يوماً من تاريخ الوصول يُطبَّق تعويض بنسبة {group.CompensationText}."
                     : "")
                : "";
            var noShowLine = group.NoShowMaxNights > 0
                ? $"\n- في حال عدم الحضور (no-show) يُحصَّل مبلغ لا يتجاوز **{group.NoShowMaxNights} ليلة**."
                : "\n- في حال عدم الحضور (no-show) لا يتم أي استرداد.";
            var phoneClause = phone != null ? $"، أو بالهاتف ({phone})" : "";
            var extra = note != null ? $"\n\n## 5. شروط إضافية\n\n{note}" : "";
            var contactNo = extra.Length > 0 ? 6 : 5;

            return TranslationNote(lang) +
$@"## 1. شروط الإلغاء

{terms}{prepaymentLine}{groupLine}{noShowLine}
- قد تختلف مدة الإلغاء ومبلغ الدفع المسبق في المواسم المزدحمة؛ **تُعرض الشروط الدقيقة المطبّقة على حجزكم في خطوة الحجز عند اختيار التواريخ** وتُحفظ في صفحة التأكيد الخاصة بكم.
- في حال المغادرة المبكرة بعد بدء الإقامة، لا يتم استرداد قيمة الليالي المتبقية.
- يمكنكم إرسال طلب الإلغاء عبر **صفحة متابعة الحجز** الموجودة في رسالة تأكيد الحجز{phoneClause} أو عبر البريد الإلكتروني.

## 2. شروط الاسترداد

- في حالات الإلغاء ضمن مدة الإلغاء المجاني يتم الاسترداد **بنفس طريقة الدفع**.
- **مدفوعات البطاقات الائتمانية/المصرفية:** يتم الاسترداد إلى البطاقة نفسها. وقد يستغرق ظهور المبلغ في بطاقتكم من 1 إلى 7 أيام عمل حسب البنك. وتُسترد المدفوعات التي تمت بعملة أجنبية بالعملة التي حُصّلت بها.
- **مدفوعات الحوالة المصرفية/EFT:** يتم الاسترداد خلال 5 أيام عمل كحد أقصى إلى رقم IBAN الذي تزوّدوننا به.
- في الحجوزات المؤكدة بدفعة مقدمة (عربون)، تُطبَّق شروط الاسترداد على مبلغ الدفعة المقدمة وفق القواعد نفسها.

## 3. تغيير التاريخ

بشرط توفر الأماكن، يمكنكم طلب تغيير التاريخ ضمن مدة الإلغاء المجاني. ويُحصَّل فرق السعر للتواريخ الجديدة أو يُسترد بشكل منفصل.

## 4. معلومات مهمة

- تندرج خدمات الإقامة ضمن **الاستثناء من حق العدول** وفقاً للمادة 15/1-ز من لائحة العقود عن بُعد؛ وتُقدَّم شروط الإلغاء والاسترداد المذكورة أعلاه بوصفها سياسة منشأتنا لرضا الضيوف.
- في حالات القوة القاهرة (الكوارث الطبيعية، الأوبئة، القيود الرسمية وغيرها) تُتاح خيارات تغيير التاريخ مجاناً أو الاسترداد الكامل.
- إذا لزم إلغاء الحجز لسبب يعود إلى المنشأة، تُعرض عليكم إقامة بديلة مكافئة أو استرداد المبلغ المدفوع بالكامل.{extra}

## {contactNo}. التواصل

{company}";
        }

        {
            var terms = freeDays > 0
                ? $"- Rezervasyonunuzu **giriş tarihinden {freeDays} gün öncesine kadar ücretsiz** iptal edebilirsiniz; ödediğiniz tutarın tamamı iade edilir.\n"
                  + $"- Giriş tarihine {freeDays} günden az süre kala yapılan iptallerde iade yapılmaz."
                : "- Rezervasyonunuzu **giriş gününe kadar ücretsiz** iptal edebilirsiniz; ödediğiniz tutarın tamamı iade edilir.";
            var prepaymentLine = prepaymentNights > 0
                ? $"\n- Rezervasyonun kesinleşmesi için **{prepaymentNights} gecelik konaklama bedeli** ön ödeme olarak alınır."
                : "";
            var groupLine = group.Threshold > 0
                ? $"\n- **{group.Threshold} kişi ve üzeri** grup rezervasyonlarında ücretsiz iptal süresi **{group.FreeCancellationDays} gündür**."
                  + (hasCompensation
                     ? $" Girişe {group.PartialRefundDays} günden az kala yapılan iptallerde {group.CompensationText} oranında tazminat uygulanır."
                     : "")
                : "";
            var noShowLine = group.NoShowMaxNights > 0
                ? $"\n- Rezervasyona gelinmemesi (no-show) durumunda en fazla **{group.NoShowMaxNights} gecelik** bedel tahsil edilir."
                : "\n- Rezervasyona gelinmemesi (no-show) durumunda iade yapılmaz.";
            var phoneClause = phone != null ? $", telefonla ({phone})" : "";
            var extra = note != null ? $"\n\n## 5. Ek Koşullar\n\n{note}" : "";
            var contactNo = extra.Length > 0 ? 6 : 5;

            return
$@"## 1. İptal Koşulları

{terms}{prepaymentLine}{groupLine}{noShowLine}
- Yoğun sezonlarda iptal süresi ve ön ödeme tutarı farklı olabilir; rezervasyonunuza uygulanan **kesin koşullar, tarih seçtiğinizde rezervasyon adımında gösterilir** ve onay sayfanıza kaydedilir.
- Konaklama başladıktan sonra erken çıkış yapılması halinde, kalan geceler için iade yapılmaz.
- İptal talebinizi; rezervasyon onay e-postanızdaki **rezervasyon takip sayfası** üzerinden{phoneClause} veya e-posta ile iletebilirsiniz.

## 2. İade Koşulları

- Ücretsiz iptal süresi içinde yapılan iptallerde iade, **ödemenin yapıldığı yöntemle** gerçekleştirilir.
- **Kredi/banka kartı ödemeleri:** İade aynı karta yapılır. Tutarın kartınıza yansıması, bankanıza bağlı olarak 1-7 iş günü sürebilir. Yabancı para ile yapılan ödemeler, tahsil edilen para birimi üzerinden iade edilir.
- **Banka havalesi/EFT ödemeleri:** İade, tarafınızca bildirilecek IBAN'a en geç 5 iş günü içinde yapılır.
- Ön ödeme (kapora) ile kesinleştirilen rezervasyonlarda iade koşulları, ödenen ön ödeme tutarı üzerinden aynı kurallarla uygulanır.

## 3. Tarih Değişikliği

Müsaitlik bulunması koşuluyla, ücretsiz iptal süresi içinde tarih değişikliği talep edebilirsiniz. Yeni tarihlerdeki fiyat farkı ayrıca tahsil edilir veya iade edilir.

## 4. Önemli Bilgilendirmeler

- Konaklama hizmetleri, Mesafeli Sözleşmeler Yönetmeliği'nin 15/1-g maddesi uyarınca **cayma hakkı istisnası** kapsamındadır; yukarıdaki iptal ve iade koşulları, işletmemizin misafir memnuniyeti politikası olarak sunulmaktadır.
- Mücbir sebep hallerinde (doğal afet, salgın, resmi kısıtlama vb.) ücretsiz tarih değişikliği veya tam iade seçenekleri sunulur.
- Tesisten kaynaklanan bir nedenle rezervasyonun iptali gerekirse, eşdeğer alternatif konaklama veya ödenen bedelin tamamının iadesi seçenekleri tarafınıza sunulur.{extra}

## {contactNo}. İletişim

{company}";
        }
    }
}
