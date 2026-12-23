using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Pansiyon tipi kuralları (docs/RATE_PLAN_BOARD_TYPES.md). Standart fiyatın tipi odanın "Standart fiyata kahvaltı dahil"
/// kutusundan gelir; plan tipi boşsa ("Standart'la aynı") odanınkini alır. Arama kartı, özet, kayıt, e-posta ve PDF
/// bu tek hesabı kullanır.
/// </summary>
public static class BoardTypes
{
    public static readonly IReadOnlyList<BoardType> All =
        [BoardType.RoomOnly, BoardType.BedAndBreakfast, BoardType.HalfBoard, BoardType.FullBoard, BoardType.AllInclusive];

    public static bool IsDefined(BoardType? board) => board == null || Enum.IsDefined(board.Value);

    /// <summary>Standart fiyatın pansiyon tipi (oda kutusu).</summary>
    public static BoardType Standard(bool roomIncludesBreakfast) =>
        roomIncludesBreakfast ? BoardType.BedAndBreakfast : BoardType.RoomOnly;

    /// <summary>Planın bu odadaki pansiyon tipi; plan yoksa ya da tipi boşsa Standart'ınki.</summary>
    public static BoardType Effective(BoardType? planBoard, bool roomIncludesBreakfast) =>
        planBoard ?? Standard(roomIncludesBreakfast);

    public static bool IncludesBreakfast(BoardType board) => board != BoardType.RoomOnly;

    /// <summary>
    /// Plan bu odada gösterilmez: tipi Standart'la aynı, pahalı ve iade edilmez değil — aynı öğünün pahalı kopyası olur.
    /// Tipi boş ("Standart'la aynı") plan bu kurala girmez; bugünkü planların görünümü değişmez.
    /// </summary>
    public static bool HiddenForRoom(BoardType? planBoard, decimal adjustmentPercent, bool nonRefundable, bool roomIncludesBreakfast) =>
        planBoard != null && planBoard == Standard(roomIncludesBreakfast) && adjustmentPercent > 0 && !nonRefundable;

    public static string Code(BoardType board) => board switch
    {
        BoardType.RoomOnly => "room_only",
        BoardType.BedAndBreakfast => "bed_and_breakfast",
        BoardType.HalfBoard => "half_board",
        BoardType.FullBoard => "full_board",
        BoardType.AllInclusive => "all_inclusive",
        _ => "room_only"
    };

    /// <summary>Çeviri anahtarı (ad).</summary>
    public static string NameKey(BoardType board) => "board." + Code(board);

    /// <summary>Çeviri anahtarı (kısa açıklama).</summary>
    public static string DescriptionKey(BoardType board) => "board." + Code(board) + "_desc";

    /// <summary>Channex rate plan <c>meal_type</c> değeri (aynı adlar).</summary>
    public static string ChannexMealType(BoardType board) => Code(board);

    /// <summary>Panel (Türkçe) adı — çeviri tablosu yüklenmeden de kullanılabilsin.</summary>
    public static string TurkishName(BoardType board) => board switch
    {
        BoardType.RoomOnly => "Sadece Oda",
        BoardType.BedAndBreakfast => "Oda + Kahvaltı",
        BoardType.HalfBoard => "Yarım Pansiyon",
        BoardType.FullBoard => "Tam Pansiyon",
        BoardType.AllInclusive => "Her Şey Dahil",
        _ => ""
    };

    public static string TurkishDescription(BoardType board) => board switch
    {
        BoardType.RoomOnly => "Öğün dahil değil",
        BoardType.BedAndBreakfast => "Kahvaltı dahil",
        BoardType.HalfBoard => "Kahvaltı ve akşam yemeği",
        BoardType.FullBoard => "Kahvaltı, öğle ve akşam yemeği",
        BoardType.AllInclusive => "Tüm öğünler ve otelin belirlediği içecekler",
        _ => ""
    };

    /// <summary>
    /// Rezervasyonda gösterilecek pansiyon metni: "Yarım Pansiyon — Kahvaltı ve akşam yemeği". Tip boşsa (eski, kanal,
    /// acente kaydı) ve kahvaltı işaretliyse "Kahvaltı dahil"; ikisi de yoksa null (satır gösterilmez).
    /// <paramref name="translate"/> çeviri anahtarını metne çevirir (misafir dili ya da panel Türkçesi).
    /// </summary>
    public static string? Describe(BoardType? board, bool legacyBreakfastIncluded, Func<string, string> translate)
    {
        if (board is { } b) return translate(NameKey(b)) + " — " + translate(DescriptionKey(b));
        return legacyBreakfastIncluded ? translate("board.legacy_breakfast") : null;
    }

    /// <summary>Panel (Türkçe) gösterimi; çeviri tablosuna bağlı değil.</summary>
    public static string? DescribeTurkish(BoardType? board, bool legacyBreakfastIncluded) =>
        board is { } b ? TurkishName(b) + " — " + TurkishDescription(b)
        : legacyBreakfastIncluded ? "Kahvaltı dahil (eski kayıt)" : null;

    /// <summary>Bootstrap Icons sınıfı (rozet).</summary>
    public static string Icon(BoardType board) => board switch
    {
        BoardType.RoomOnly => "bi-door-closed",
        BoardType.BedAndBreakfast => "bi-cup-hot",
        BoardType.HalfBoard or BoardType.FullBoard => "bi-egg-fried",
        BoardType.AllInclusive => "bi-stars",
        _ => "bi-door-closed"
    };
}
