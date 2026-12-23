namespace IVA.HotelManagement.Core.Helpers;

// 24.09.2026: Otel geneli iptal/ön ödeme ayarlarının anahtarları ve okunması tek yerde.
// Sezon bazlı koşullar CancellationPolicy tablosunda; buradakiler tüm otel için geçerli
// olan ve sezona bağlı olmayan değerler (grup kuralı, no-show, varsayılan koşul).
public static class CancellationPolicySettings
{
    public const string DefaultFreeDaysKey = "cancellation_default_free_days";
    public const string DefaultPrepaymentNightsKey = "cancellation_default_prepayment_nights";
    public const string GroupThresholdKey = "cancellation_group_threshold";
    public const string GroupFreeDaysKey = "cancellation_group_free_days";
    public const string GroupPartialDaysKey = "cancellation_group_partial_days";
    public const string GroupCompensationKey = "cancellation_group_compensation_text";
    public const string NoShowMaxNightsKey = "cancellation_noshow_max_nights";
    public const string ExtraNoteKey = "cancellation_policy_note";

    public static int DefaultFreeDays(IReadOnlyDictionary<string, string?> settings) =>
        Read(settings, DefaultFreeDaysKey, CancellationPolicyResolver.DefaultFreeCancellationDays);

    public static int DefaultPrepaymentNights(IReadOnlyDictionary<string, string?> settings) =>
        Read(settings, DefaultPrepaymentNightsKey, CancellationPolicyResolver.DefaultPrepaymentNights);

    public static GroupPolicySettings Group(IReadOnlyDictionary<string, string?> settings) => new(
        Read(settings, GroupThresholdKey, CancellationPolicyResolver.DefaultGroupThreshold),
        Read(settings, GroupFreeDaysKey, CancellationPolicyResolver.DefaultGroupFreeCancellationDays),
        Read(settings, GroupPartialDaysKey, CancellationPolicyResolver.DefaultGroupPartialRefundDays),
        Text(settings, GroupCompensationKey),
        Read(settings, NoShowMaxNightsKey, CancellationPolicyResolver.DefaultNoShowMaxNights));

    public static string? ExtraNote(IReadOnlyDictionary<string, string?> settings) =>
        Text(settings, ExtraNoteKey);

    /// <summary>04.10.2026: notun dildeki karşılığı (cancellation_policy_note_en …); yoksa Türkçe not.</summary>
    public static string? ExtraNote(IReadOnlyDictionary<string, string?> settings, string? lang) =>
        string.IsNullOrWhiteSpace(lang) || lang.Equals("tr", StringComparison.OrdinalIgnoreCase)
            ? ExtraNote(settings)
            : Text(settings, ExtraNoteKeyFor(lang)) ?? ExtraNote(settings);

    public static string ExtraNoteKeyFor(string lang) => $"{ExtraNoteKey}_{lang.ToLowerInvariant()}";

    private static int Read(IReadOnlyDictionary<string, string?> settings, string key, int fallback) =>
        settings.TryGetValue(key, out var raw) && int.TryParse(raw, out var value) && value >= 0
            ? value
            : fallback;

    private static string? Text(IReadOnlyDictionary<string, string?> settings, string key) =>
        settings.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw)
            ? raw.Trim()
            : null;
}
