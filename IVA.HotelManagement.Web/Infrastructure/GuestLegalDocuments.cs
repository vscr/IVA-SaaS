using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;

namespace IVA.HotelManagement.Web.Infrastructure;

/// <summary>
/// Rezervasyon sihirbazının koşul onayındaki yasal belgeler (Heritage <c>LegalController.Documents</c>). <b>SaaS farkı:</b>
/// belgeler CMS sayfasıdır (<c>Page.LegalDocument</c>); yalnız yayında olanlar gösterilir, metni boş olan sayfaya
/// otelin güncel ayarlarıyla taslak basılır (yasal sayfayla aynı kural, <see cref="FillDraft"/>).
/// </summary>
public static class GuestLegalDocuments
{
    /// <param name="Id">Belge türü (<c>LegalDrafts</c> anahtarı).</param>
    /// <param name="Path">Dil öneki olmadan sayfa adresi ("/mesafeli-satis-sozlesmesi").</param>
    /// <param name="OnlyTurkish">İstenen dilde metin yok, varsayılan dildeki metin gösteriliyor.</param>
    public sealed record Document(string Id, string Path, string Title, string Content, bool OnlyTurkish);

    // Sıra, onay kutusundaki bağlantı sırasıdır (Heritage: mesafeli satış, iptal-iade, gizlilik).
    private static readonly string[] Order = [LegalDrafts.DistanceSales, LegalDrafts.CancellationRefund, LegalDrafts.Privacy];

    public static async Task<IReadOnlyList<Document>> LoadAsync(IPageService pages, ISiteSettingService settings,
        string? paymentProvider, string lang)
    {
        var legalPages = (await pages.GetAllAsync())
            .Where(p => p.IsPublished && LegalDrafts.IsKnown(p.LegalDocument))
            .OrderBy(p => Array.IndexOf(Order, p.LegalDocument))
            .ThenBy(p => p.SortOrder)
            .ToList();
        if (legalPages.Count == 0) return Array.Empty<Document>();

        var settingValues = await settings.GetAllAsync();
        var documents = new List<Document>();
        foreach (var listed in legalPages.DistinctBy(p => p.LegalDocument))
        {
            var page = await pages.GetBySlugAsync(listed.Slug, lang);
            if (page == null) continue;
            FillDraft(page, settingValues, paymentProvider, lang);
            if (string.IsNullOrWhiteSpace(page.Content)) continue; // boş metin için "okundu" izlenimi verilmez
            documents.Add(new Document(page.LegalDocument!, "/" + page.Slug, page.Title, page.Content!,
                page.FallbackLanguageCode != null));
        }
        return documents;
    }

    /// <summary>
    /// Yasal sayfanın metni panelde boşsa güncel ayarlarla doldurulan taslak (<c>LegalDrafts</c>). Taslağı olmayan dilde
    /// Türkçe taslak kullanılır ve sayfa bunu bilir (<see cref="PageDetailDto.FallbackLanguageCode"/>).
    /// </summary>
    public static void FillDraft(PageDetailDto page, IReadOnlyDictionary<string, string?> settings, string? paymentProvider, string lang)
    {
        if (!LegalDrafts.IsKnown(page.LegalDocument) || !string.IsNullOrWhiteSpace(page.Content)) return;

        // Ödeme kuruluşu adı için otelin aktif sağlayıcısı (site ayarı değil, ödeme yapılandırması).
        var values = new Dictionary<string, string?>(settings)
        {
            [LegalDrafts.PaymentProviderKey] = paymentProvider
        };
        page.Content = LegalDrafts.Build(page.LegalDocument!, values, lang);
        if (page.Content == null)
        {
            page.Content = LegalDrafts.Build(page.LegalDocument!, values, "tr");
            page.FallbackLanguageCode ??= "tr";
        }
    }
}
