namespace IVA.HotelManagement.Core.Helpers;

public static class AgencyApprovalTimeout
{
    public const string SettingKey = "reservation_timeout_agency_hours";
    public const int DefaultHours = 24;
    public const int MaxHours = 720;

    public static int Hours(IReadOnlyDictionary<string, string?> settings) =>
        int.TryParse(settings.GetValueOrDefault(SettingKey), out var hours) && hours is >= 1 and <= MaxHours
            ? hours : DefaultHours;
}
