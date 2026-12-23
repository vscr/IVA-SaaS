using System.Text.Json;

namespace IVA.HotelManagement.Core.Helpers;

public static class HeroSlides
{
    public const string SettingKey = "hero_slides";
    public const string LegacyKey = "hero_image";
    public const int MaxSlides = 10;

    public static List<string> FromSettings(IReadOnlyDictionary<string, string?> settings)
    {
        var slides = Parse(settings.GetValueOrDefault(SettingKey));
        if (slides.Count > 0) return slides;
        var legacy = settings.GetValueOrDefault(LegacyKey)?.Trim();
        return string.IsNullOrWhiteSpace(legacy) ? [] : [legacy];
    }

    public static List<string> Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        try
        {
            return (JsonSerializer.Deserialize<List<string>>(raw) ?? [])
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => path.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaxSlides)
                .ToList();
        }
        catch (JsonException) { return []; }
    }

    public static string Serialize(IEnumerable<string> paths) => JsonSerializer.Serialize(
        paths.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxSlides).ToList());

    public static List<string> Move(IReadOnlyList<string> slides, string path, int direction)
    {
        var result = slides.ToList();
        var index = result.FindIndex(item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase));
        var destination = index + Math.Sign(direction);
        if (index < 0 || destination < 0 || destination >= result.Count) return result;
        (result[index], result[destination]) = (result[destination], result[index]);
        return result;
    }
}
