using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace IVA.HotelManagement.Application.Services;

public class ReservationPdfService : IReservationPdfService
{
    private readonly ApplicationDbContext _context;
    private readonly ITranslationService _translationService;
    private readonly ISiteSettingService _settingService;
    private readonly ITenantSiteAddress? _siteAddress;

    // Bağlantı kökü platformdaki otel adresidir (docs/TENANT_PLATFORM_ONBOARDING.md "Site adresi"); adres yoksa PDF'e bağlantı satırı basılmaz.
    public ReservationPdfService(
        ApplicationDbContext context,
        ITranslationService translationService,
        ISiteSettingService settingService,
        ITenantSiteAddress? siteAddress = null)
    {
        _context = context;
        _translationService = translationService;
        _settingService = settingService;
        _siteAddress = siteAddress;
    }

    public async Task<byte[]?> GenerateConfirmationPdfAsync(int reservationId, string lang)
    {
        var reservation = await _context.Reservations
            .Include(r => r.Room)
            .FirstOrDefaultAsync(r => r.Id == reservationId);

        if (reservation == null || reservation.Status != ReservationStatus.Confirmed)
            return null;

        var t = await _translationService.GetTranslationsForLanguageAsync(lang);
        var settings = await _settingService.GetAllAsync();
        var isRtl = lang == "ar";
        // Vergi dökümü (Heritage TaxPolicy) — rezervasyonda dondurulan oranlarla; döküm yoksa basılmaz.
        var tax = await TaxPolicyLoader.BreakdownAsync(_context, new[] { reservation });

        string T(string key, string fallback) =>
            t.TryGetValue(key, out var v) && !string.IsNullOrEmpty(v) ? v : fallback;

        // Fiyat seçeneği ve pansiyon (docs/RATE_PLAN_BOARD_TYPES.md §7). Plan adı varsayılan dilde dondurulduğu için yalnız
        // varsayılan dildeki PDF'te; pansiyon dondurulan koddan PDF dilinde.
        var defaultLang = await _context.Languages.AsNoTracking().Where(l => l.IsDefault).Select(l => l.Code).FirstOrDefaultAsync() ?? "tr";
        var planName = string.Equals(defaultLang, lang, StringComparison.OrdinalIgnoreCase) ? reservation.RatePlanName : null;
        var boardText = BoardTypes.Describe(reservation.BoardType, reservation.BreakfastIncluded, key => T(key, BoardFallback(key)));

        // ar-SA varsayılan olarak Hicri takvim basar; DisplayCulture Arapçayı Miladi takvime zorlar.
        var culture = IVA.HotelManagement.Core.Helpers.DisplayCulture.For(lang);

        PdfDocumentFonts.EnsureRegistered();
        var fontFamilies = isRtl
            ? new[] { BundledDocumentFonts.ArabicFamily, BundledDocumentFonts.LatinFamily }
            : new[] { BundledDocumentFonts.LatinFamily, BundledDocumentFonts.ArabicFamily };

        // iCal senkronizasyonu üzerinden (Booking/Airbnb) gelen rezervasyonlarda
        // tutar bilgisi gösterilmez — bu rezervasyonların ödemesi ilgili platform
        // üzerinden tahsil edildiği için fiyat bilgisi misafire yanıltıcı olabilir.
        var isExternalSource = reservation.Source == ReservationSources.Booking
                             || reservation.Source == ReservationSources.Airbnb;

        // Dile göre oda listesi sayfası linki (TR prefix'siz, EN/AR prefix'li)
        var baseUrl = _siteAddress == null ? null : await _siteAddress.GetBaseUrlAsync();
        var siteName = settings.GetValueOrDefault("site_name") ?? "Hotel Management";
        var reservationCode = ReservationCode.FromSettings(settings, reservation.Id);
        var roomsUrl = baseUrl == null ? null : lang switch
        {
            "en" => $"{baseUrl}/en/Room",
            "ar" => $"{baseUrl}/ar/Room",
            _ => $"{baseUrl}/Room"
        };

        var document = Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(40);
                page.DefaultTextStyle(x => x.FontSize(11).FontFamily(fontFamilies));

                if (isRtl)
                    page.ContentFromRightToLeft();

                page.Header().Column(col =>
                {
                    col.Item().Row(row =>
                    {
                        row.RelativeItem().Text(siteName).FontSize(22).Bold().FontColor("#2C5530");
                        row.RelativeItem().AlignRight().Text(T("pdf.title", "Rezervasyon Onayı")).FontSize(16).SemiBold();
                    });
                    col.Item().PaddingTop(10).LineHorizontal(1).LineColor("#2C5530");
                });

                page.Content().PaddingVertical(20).Column(col =>
                {
                    col.Spacing(8);

                    col.Item().Text($"{T("email.field.reservation_no", "Rezervasyon No")}: {reservationCode}")
                        .FontSize(14).Bold();

                    col.Item().PaddingTop(10).Element(e => DetailRow(e, T("email.field.villa", "Oda"), $"{reservation.Room.Name} (Oda {reservation.Room.RoomCode})"));
                    if (!string.IsNullOrWhiteSpace(planName))
                        col.Item().Element(e => DetailRow(e, T("rateplan.label", "Fiyat seçeneği"), planName));
                    if (boardText != null)
                        col.Item().Element(e => DetailRow(e, T("board.label", "Pansiyon"), boardText));
                    col.Item().Element(e => DetailRow(e, T("reservation.guest_name", "Ad Soyad"), reservation.GuestName));

                    if (!string.IsNullOrEmpty(reservation.GuestPhone))
                        col.Item().Element(e => DetailRow(e, T("reservation.guest_phone", "Telefon"), reservation.GuestPhone));

                    if (!string.IsNullOrEmpty(reservation.GuestEmail))
                        col.Item().Element(e => DetailRow(e, T("reservation.guest_email", "E-posta"), reservation.GuestEmail));

                    col.Item().Element(e => DetailRow(e, T("reservation.checkin", "Giriş Tarihi"), reservation.CheckInDate.ToString("dd MMMM yyyy, dddd", culture)));
                    col.Item().Element(e => DetailRow(e, T("reservation.checkout", "Çıkış Tarihi"), reservation.CheckOutDate.ToString("dd MMMM yyyy, dddd", culture)));
                    col.Item().Element(e => DetailRow(e, T("reservation.nights", "Gece Sayısı"), $"{reservation.NightCount}"));
                    col.Item().Element(e => DetailRow(e, T("reservation.adult_count", "Yetişkin Sayısı"), $"{reservation.GuestCount}"));
                    col.Item().Element(e => DetailRow(e, T("reservation.child_count", "Çocuk Sayısı"), $"{reservation.ChildCount}"));

                    // Tutar bilgisi sadece site/manuel kaynaklı rezervasyonlarda gösterilir
                    if (!isExternalSource)
                    {
                        col.Item().PaddingTop(10).LineHorizontal(0.5f).LineColor("#ddd");

                        col.Item().PaddingTop(10).Element(e => DetailRow(e, T("reservation.total_price", "Toplam Tutar"), $"₺{MoneyFormat.Display(reservation.TotalPrice)}", true));
                        col.Item().Element(e => DetailRow(e, T("confirmation.paid_label", "Ödenen"), $"₺{MoneyFormat.Display(reservation.PaidAmount)}", true));

                        if (tax != null)
                        {
                            col.Item().PaddingTop(8).Text(T("tax.title", "Vergi dökümü")).FontSize(10).Bold();
                            col.Item().Element(e => DetailRow(e, T("tax.net", "Konaklama bedeli (vergiler hariç)"), $"₺{MoneyFormat.N2(tax.Net)}"));
                            if (tax.VatRate > 0)
                                col.Item().Element(e => DetailRow(e, string.Format(T("tax.vat", "KDV (%{0})"), IVA.HotelManagement.Core.Helpers.TaxPolicy.FormatRate(tax.VatRate)), $"₺{MoneyFormat.N2(tax.Vat)}"));
                            if (tax.AccommodationRate > 0)
                                col.Item().Element(e => DetailRow(e, string.Format(T("tax.accommodation_tax", "Konaklama vergisi (%{0})"), IVA.HotelManagement.Core.Helpers.TaxPolicy.FormatRate(tax.AccommodationRate)), $"₺{MoneyFormat.N2(tax.AccommodationTax)}"));
                            if (tax.Extras > 0)
                                col.Item().Element(e => DetailRow(e, T("tax.extras", "Ek hizmetler (vergiler dahil)"), $"₺{MoneyFormat.N2(tax.Extras)}"));
                        }
                    }

                    col.Item().PaddingTop(20).Background("#e8f5e9").Padding(12).Text(T("confirmation.confirmed_note", "Rezervasyonunuz onaylanmıştır."))
                        .FontSize(10).FontColor("#2e7d32");
                });

                page.Footer().Column(col =>
                {
                    col.Item().LineHorizontal(0.5f).LineColor("#ddd");

                    col.Item().PaddingTop(8).AlignCenter().Text(text =>
                    {
                        text.Span($"{siteName} — ").FontSize(9).FontColor("#999");
                        text.Span(settings.GetValueOrDefault("contact_address") ?? "İzmir, Türkiye").FontSize(9).FontColor("#999");
                    });

                    col.Item().AlignCenter().Text(text =>
                    {
                        text.Span($"{settings.GetValueOrDefault("contact_phone") ?? ""}  |  {settings.GetValueOrDefault("contact_email") ?? ""}")
                            .FontSize(9).FontColor("#999");
                    });

                    // Tüm odalarımızı görüntüleme linki — dile göre üretilir
                    if (roomsUrl != null)
                        col.Item().PaddingTop(4).AlignCenter().Text(text =>
                        {
                            text.Span(T("pdf.view_all_rooms", "Tüm odalarımızı görüntüleyin")).FontSize(9).FontColor("#999");
                            text.Span(": ").FontSize(9).FontColor("#999");
                            text.Span(roomsUrl).FontSize(9).FontColor("#2C5530").Underline();
                        });
                });
            });
        });

        return document.GeneratePdf();
    }

    private static void DetailRow(IContainer container, string label, string value, bool highlight = false)
    {
        container.Row(row =>
        {
            row.RelativeItem(2).Text(label).FontSize(10).FontColor("#888");
            row.RelativeItem(3).AlignRight().Text(value)
                .FontSize(highlight ? 13 : 11)
                .FontColor(highlight ? "#2C5530" : "#333")
                .SemiBold();
        });
    }
    // Çeviri tablosunda pansiyon anahtarı yoksa Türkçe metin.
    private static string BoardFallback(string key)
    {
        if (key == "board.legacy_breakfast") return "Kahvaltı dahil";
        foreach (var b in BoardTypes.All)
        {
            if (key == BoardTypes.NameKey(b)) return BoardTypes.TurkishName(b);
            if (key == BoardTypes.DescriptionKey(b)) return BoardTypes.TurkishDescription(b);
        }
        return key;
    }
}
