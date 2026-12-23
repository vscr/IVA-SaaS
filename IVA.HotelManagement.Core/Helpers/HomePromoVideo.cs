using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>Tenant-managed YouTube film with the reference embed behavior.</summary>
public sealed partial record HomePromoVideo(bool Enabled = false, string? VideoId = null)
{
    public const string SettingKey = "home_promo_video";
    [JsonIgnore]
    public bool IsVisible => Enabled && IsValidId(VideoId);
    [JsonIgnore]
    public string? WatchUrl => IsValidId(VideoId) ? $"https://www.youtube.com/watch?v={VideoId}" : null;
    [JsonIgnore]
    public string? EmbedUrl => IsValidId(VideoId)
        ? $"https://www.youtube-nocookie.com/embed/{VideoId}?controls=0&autoplay=1&mute=1&loop=1&playlist={VideoId}&rel=0"
        : null;

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{11}\z", RegexOptions.CultureInvariant)]
    private static partial Regex VideoIdPattern();

    public static bool IsValidId(string? value) => value is not null && VideoIdPattern().IsMatch(value);

    public static HomePromoVideo FromSettings(IReadOnlyDictionary<string, string?> settings)
    {
        var raw = settings.GetValueOrDefault(SettingKey);
        if (string.IsNullOrWhiteSpace(raw)) return new();
        try
        {
            return JsonSerializer.Deserialize<HomePromoVideo>(raw) ?? new();
        }
        catch (JsonException) { return new(); }
    }

    public string Serialize() => JsonSerializer.Serialize(this);

    public static bool TryParseUrl(string? input, out string? videoId)
    {
        videoId = null;
        var text = input?.Trim();
        if (string.IsNullOrEmpty(text)) return true;
        if (text.Length > 2048 || !Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
            return false;

        var segments = uri.AbsolutePath.Trim('/').Split('/');
        string? candidate = null;
        if (uri.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase) && segments.Length == 1)
            candidate = segments[0];
        else if (uri.Host is "youtube.com" or "www.youtube.com" or "m.youtube.com"
                 or "youtube-nocookie.com" or "www.youtube-nocookie.com")
        {
            if (segments.Length == 2 && segments[0] is "embed" or "shorts" or "live")
                candidate = segments[1];
            else if (segments.Length == 1 && segments[0] == "watch")
            {
                var ids = uri.Query.TrimStart('?').Split('&')
                    .Select(part => part.Split('=', 2))
                    .Where(pair => pair.Length == 2 && pair[0] == "v")
                    .Select(pair => pair[1]).ToArray();
                if (ids.Length == 1) candidate = ids[0];
            }
        }

        if (!IsValidId(candidate)) return false;
        videoId = candidate;
        return true;
    }

}
