using System.Globalization;
using IVA.HotelManagement.Core.Interfaces;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Heritage konaklama koşulları: giriş-çıkış saati, evcil hayvan ve sigara
/// <b>site genelinde tek ayardır</b>; oda başına değer yoktur. Oda detayı, rezervasyon ekranları,
/// onay sayfası, e-posta ve PDF bu sınıftan okur — başka yerde ayrı değer üretme.
/// Saat ayarı yoksa/bozuksa 15:00 / 11:00; evcil hayvan/sigara boşsa "belirtilmemiş" (<c>null</c>)
/// ve misafire hiç gösterilmez.
/// </summary>
public sealed record StayPolicy(TimeOnly CheckInTime, TimeOnly CheckOutTime, bool? PetsAllowed, bool? SmokingAllowed)
{
    public const string CheckInTimeKey = "checkin_time";
    public const string CheckOutTimeKey = "checkout_time";
    public const string PetsKey = "pets_policy";
    public const string SmokingKey = "smoking_policy";


    public const string Allowed = "allowed";
    public const string NotAllowed = "not_allowed";

    public static readonly TimeOnly DefaultCheckInTime = new(15, 0);
    public static readonly TimeOnly DefaultCheckOutTime = new(11, 0);

    public static StayPolicy Default { get; } = new(DefaultCheckInTime, DefaultCheckOutTime, null, null);

    public string CheckInText => FormatTime(CheckInTime);
    public string CheckOutText => FormatTime(CheckOutTime);

    public static StayPolicy FromSettings(IReadOnlyDictionary<string, string?> settings) => new(
        ParseTime(settings.GetValueOrDefault(CheckInTimeKey)) ?? DefaultCheckInTime,
        ParseTime(settings.GetValueOrDefault(CheckOutTimeKey)) ?? DefaultCheckOutTime,
        ParseFlag(settings.GetValueOrDefault(PetsKey)),
        ParseFlag(settings.GetValueOrDefault(SmokingKey)));

    public static async Task<StayPolicy> LoadAsync(ISiteSettingService settings) =>
        FromSettings(await settings.GetAllAsync());

    /// <summary>"HH:mm" (ya da "HH:mm:ss") okur; boş/geçersiz değer <c>null</c>.</summary>
    public static TimeOnly? ParseTime(string? value)
    {
        var v = value?.Trim();
        if (string.IsNullOrEmpty(v)) return null;
        return TimeOnly.TryParseExact(v, new[] { "H:mm", "HH:mm", "HH:mm:ss" }, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var t) ? t : null;
    }

    public static string FormatTime(TimeOnly time) => time.ToString("HH\\:mm", CultureInfo.InvariantCulture);

    /// <summary>"allowed" → true, "not_allowed" → false, diğer her şey → belirtilmemiş.</summary>
    public static bool? ParseFlag(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Allowed => true,
        NotAllowed => false,
        _ => null
    };

    public static string? FormatFlag(bool? value) => value switch
    {
        true => Allowed,
        false => NotAllowed,
        null => null
    };
}
