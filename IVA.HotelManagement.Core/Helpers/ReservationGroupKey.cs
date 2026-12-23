namespace IVA.HotelManagement.Core.Helpers;

/// <summary>Web ve panel çoklu oda grubunun ExternalId anahtarı; kanal kimliği değildir.</summary>
public static class ReservationGroupKey
{
    public const string Prefix = "GRP-";
    public static bool IsGroup(string? externalId) =>
        externalId?.StartsWith(Prefix, StringComparison.Ordinal) == true;
}
