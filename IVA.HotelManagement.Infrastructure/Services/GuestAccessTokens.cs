using System.Security.Cryptography;
using System.Text;

namespace IVA.HotelManagement.Infrastructure.Services;

/// <summary>
/// Guest link secrets for reservation confirmation, PDF and online payment. A numeric reservation id is never
/// enough: the caller must present the reservation's token (tenant-scoped through the EF query filters) or
/// have an authorized staff session.
/// </summary>
public static class GuestAccessTokens
{
    public const string QueryKey = "t";

    /// <summary>256-bit random token, URL-safe base64 (43 characters).</summary>
    public static string Create() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Constant-time comparison; a missing stored or provided token never matches.</summary>
    public static bool Matches(string? stored, string? provided)
    {
        if (string.IsNullOrEmpty(stored) || string.IsNullOrEmpty(provided) || provided.Length > 128)
            return false;
        var expected = Encoding.UTF8.GetBytes(stored);
        var actual = Encoding.UTF8.GetBytes(provided);
        return expected.Length == actual.Length && CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    /// <summary>"?t=…" for a guest link, or empty when there is no token.</summary>
    public static string Query(string? token) =>
        string.IsNullOrEmpty(token) ? string.Empty : $"?{QueryKey}={Uri.EscapeDataString(token)}";
}
