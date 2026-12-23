using System.Text.Json;

namespace IVA.HotelManagement.Infrastructure.Services.Channels;

/// <summary>Only provider-issued task UUIDs are certification evidence; HTTP success alone is insufficient.</summary>
public static class ChannexTaskEvidence
{
    public static IReadOnlyList<string> FromResponse(JsonElement response)
    {
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array) return [];
        return data.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object
                && item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "task")
            .Select(item => item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null)
            .Where(id => Guid.TryParse(id, out _)).Select(id => Guid.Parse(id!).ToString("D")).Distinct().ToArray();
    }

    public static IReadOnlyList<string> FromPayload(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("TaskIds", out var ids) || ids.ValueKind != JsonValueKind.Array) return [];
            return ids.EnumerateArray().Where(id => id.ValueKind == JsonValueKind.String && Guid.TryParse(id.GetString(), out _))
                .Select(id => Guid.Parse(id.GetString()!).ToString("D")).Distinct().ToArray();
        }
        catch (JsonException) { return []; }
    }
}
