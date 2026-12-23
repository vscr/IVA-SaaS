using IVA.HotelManagement.Infrastructure.Services;
using QuestPDF.Drawing;

namespace IVA.HotelManagement.Application.Services;

internal static class PdfDocumentFonts
{
    // Lazy's publication lock registers all weights before any caller starts PDF generation.
    private static readonly Lazy<bool> Registered = new(() =>
    {
        foreach (var name in BundledDocumentFonts.Files)
        {
            using var stream = BundledDocumentFonts.Open(name);
            FontManager.RegisterFont(stream);
        }
        return true;
    });

    public static void EnsureRegistered() => _ = Registered.Value;
}
