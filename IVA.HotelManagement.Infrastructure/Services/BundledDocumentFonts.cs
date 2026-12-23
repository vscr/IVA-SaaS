using ClosedXML.Excel;
using ClosedXML.Graphics;

namespace IVA.HotelManagement.Infrastructure.Services;

/// <summary>Document fonts travel in the assembly; Excel measurement never scans host fonts.</summary>
public static class BundledDocumentFonts
{
    public const string LatinFamily = "Noto Sans";
    public const string ArabicFamily = "Noto Sans Arabic";
    public static IReadOnlyList<string> Files { get; } = Array.AsReadOnly(new[]
    {
        "NotoSans-Regular.ttf", "NotoSans-SemiBold.ttf", "NotoSans-Bold.ttf",
        "NotoSansArabic-Regular.ttf", "NotoSansArabic-SemiBold.ttf", "NotoSansArabic-Bold.ttf"
    });

    private static readonly Lazy<IXLGraphicEngine> ExcelEngine = new(CreateExcelEngine);

    public static Stream Open(string name) =>
        typeof(BundledDocumentFonts).Assembly.GetManifestResourceStream(
            "IVA.HotelManagement.Infrastructure.Assets.Fonts." + name)
        ?? throw new InvalidOperationException("A bundled document font is missing.");

    public static XLWorkbook CreateWorkbook()
    {
        var workbook = new XLWorkbook(new LoadOptions { GraphicEngine = ExcelEngine.Value });
        workbook.Style.Font.FontName = LatinFamily;
        return workbook;
    }

    private static IXLGraphicEngine CreateExcelEngine()
    {
        var streams = Files.Select(Open).ToArray();
        try { return DefaultGraphicEngine.CreateOnlyWithFonts(streams[0], streams.Skip(1).ToArray()); }
        finally { foreach (var stream in streams) stream.Dispose(); }
    }
}
