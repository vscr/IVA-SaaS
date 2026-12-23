namespace IVA.HotelManagement.Core.Helpers;

// 24.09.2026: Bir rezervasyona hangi iptal/ön ödeme koşulunun uygulanacağını belirler.
//
// ⚠️ BU SINIF TAZMİNAT HESAPLAMAZ. Brifte açıkça istenmedi: iptal/no-show durumunda ne kadar
// kesinti yapılacağı otelin kararıdır, sistem yalnızca koşulu GÖSTERİR ve rezervasyon anında
// DONDURUR. Buradaki grup alanları da metin üretmek içindir, hesap için değil.
//
// Kural sırası:
//   1. Misafir sayısı grup eşiğine ulaştıysa GRUP koşulu uygulanır (otel geneli ayar).
//   2. Değilse giriş tarihine denk gelen sezon koşulu uygulanır.
//   3. Sezon yoksa varsayılan koşul uygulanır.
public sealed record CancellationSeason(
    int Id,
    string Name,
    DateTime StartDate,
    DateTime EndDate,
    int FreeCancellationDays,
    int PrepaymentNights,
    string? Note,
    int SortOrder);

public sealed record GroupPolicySettings(
    int Threshold,
    int FreeCancellationDays,
    int PartialRefundDays,
    string? CompensationText,
    int NoShowMaxNights);

public sealed record CancellationPolicyOutcome(
    string Name,
    int FreeCancellationDays,
    int PrepaymentNights,
    DateTime FreeCancellationUntil,
    bool IsGroup,
    string? Note,
    int? SeasonId)
{
    /// <summary>
    /// Ücretsiz iptal süresi rezervasyon anında zaten geçmiş mi? (Son dakika rezervasyonu:
    /// giriş 5 gün sonra ama koşul 14 gün diyorsa iptal hakkı hiç doğmaz.)
    /// Bu durumda misafire "bu rezervasyon için ücretsiz iptal hakkı bulunmuyor" denir.
    /// </summary>
    public bool FreeCancellationAlreadyPassed(DateTime today) =>
        FreeCancellationUntil.Date < today.Date;
}

public static class CancellationPolicyResolver
{
    public const int DefaultFreeCancellationDays = 14;
    public const int DefaultPrepaymentNights = 1;
    public const int DefaultGroupThreshold = 11;
    public const int DefaultGroupFreeCancellationDays = 21;
    public const int DefaultGroupPartialRefundDays = 14;
    public const int DefaultNoShowMaxNights = 3;

    public const string DefaultPolicyName = "Genel koşullar";
    public const string GroupPolicyName = "Grup rezervasyonu";

    public static CancellationPolicyOutcome Resolve(
        IReadOnlyList<CancellationSeason> seasons,
        DateTime checkInDate,
        int guestCount,
        GroupPolicySettings group,
        int defaultFreeCancellationDays = DefaultFreeCancellationDays,
        int defaultPrepaymentNights = DefaultPrepaymentNights)
    {
        var season = FindSeason(seasons, checkInDate);

        // 1) Grup — otel geneli kural, sezondan bağımsız
        if (group.Threshold > 0 && guestCount >= group.Threshold)
        {
            return new CancellationPolicyOutcome(
                GroupPolicyName,
                group.FreeCancellationDays,
                // Grupta ayrı bir ön ödeme gecesi tanımlı değil; sezonunki geçerli kalır.
                season?.PrepaymentNights ?? defaultPrepaymentNights,
                Subtract(checkInDate, group.FreeCancellationDays),
                IsGroup: true,
                Note: null,
                SeasonId: season?.Id);
        }

        // 2) Sezon
        if (season != null)
        {
            return new CancellationPolicyOutcome(
                season.Name,
                season.FreeCancellationDays,
                season.PrepaymentNights,
                Subtract(checkInDate, season.FreeCancellationDays),
                IsGroup: false,
                season.Note,
                season.Id);
        }

        // 3) Varsayılan
        return new CancellationPolicyOutcome(
            DefaultPolicyName,
            defaultFreeCancellationDays,
            defaultPrepaymentNights,
            Subtract(checkInDate, defaultFreeCancellationDays),
            IsGroup: false,
            Note: null,
            SeasonId: null);
    }

    /// <summary>Giriş tarihine denk gelen sezon; birden çoksa küçük sıra numarası kazanır.</summary>
    public static CancellationSeason? FindSeason(
        IReadOnlyList<CancellationSeason> seasons, DateTime checkInDate)
    {
        var day = checkInDate.Date;

        return seasons
            .Where(s => s.StartDate.Date <= day && day <= s.EndDate.Date)
            .OrderBy(s => s.SortOrder)
            .ThenBy(s => s.Id)
            .FirstOrDefault();
    }

    /// <summary>Ön ödemenin kaç geceye karşılık geldiği — konaklama süresini aşamaz.</summary>
    public static int EffectivePrepaymentNights(int prepaymentNights, int totalNights)
    {
        if (prepaymentNights <= 0 || totalNights <= 0) return 0;
        return prepaymentNights > totalNights ? totalNights : prepaymentNights;
    }

    // 0 gün = giriş gününe kadar ücretsiz iptal. Negatif değer anlamsız, 0'a çekilir.
    private static DateTime Subtract(DateTime checkInDate, int days) =>
        checkInDate.Date.AddDays(-Math.Max(days, 0));
}
