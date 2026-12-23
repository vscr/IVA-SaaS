using System.Globalization;
using System.Text.Json;

namespace IVA.HotelManagement.Infrastructure.Services.Channels;

// Explicit allow-list: payment card/guarantee/raw_message data never enters the local inbox.
public sealed record ChannexBookingData(string RevisionId, string BookingId, string PropertyId, string Status,
    string Ota, string OtaCode, string Currency, string GuestName, string Email, string Phone,
    string Arrival, string Departure, decimal? Amount, IReadOnlyList<ChannexBookingRoom> Rooms)
{
    public static ChannexBookingData Parse(JsonElement item)
    {
        var a = item.GetProperty("attributes");
        var status = Text(a, "status");
        var modification = status == "modified";
        var rooms = new List<ChannexBookingRoom>();
        if (a.TryGetProperty("rooms", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var room in list.EnumerateArray())
            {
                room.TryGetProperty("occupancy", out var occupancy);
                room.TryGetProperty("meta", out var meta);
                var children = Number(occupancy, "children", 0, modification);
                var infants = Number(occupancy, "infants", 0, modification);
                var dependents = children < 0 || infants < 0 || children > int.MaxValue - infants ? -1 : children + infants;
                rooms.Add(new(Text(room, "room_type_id"), Text(room, "rate_plan_id"), Text(room, "checkin_date"),
                    Text(room, "checkout_date"), Money(room, "amount"),
                    Number(occupancy, "adults", modification ? -1 : 1, modification), dependents)
                { ParentRatePlanId = Text(meta, "parent_rate_plan_id") });
            }
        a.TryGetProperty("customer", out var customer);
        return new(Text(item, "id"), Text(a, "booking_id"), Text(a, "property_id"), status,
            Text(a, "ota_name"), Text(a, "ota_reservation_code"), Text(a, "currency"),
            (Text(customer, "name") + " " + Text(customer, "surname")).Trim(), Text(customer, "mail"), Text(customer, "phone"),
            Text(a, "arrival_date"), Text(a, "departure_date"), Money(a, "amount"), rooms);
    }
    private static string Text(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    private static int Number(JsonElement e, string key, int fallback, bool strict)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(key, out var v)) return fallback;
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : strict ? -1 : fallback;
    }
    private static decimal? Money(JsonElement e, string key)
    {
        if (!e.TryGetProperty(key, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var number)) return number;
        return v.ValueKind == JsonValueKind.String && decimal.TryParse(v.GetString(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : null;
    }
}
public sealed record ChannexBookingRoom(string RoomTypeId, string RatePlanId, string Arrival, string Departure, decimal? Amount, int Adults, int Children)
{
    public string? ParentRatePlanId { get; init; }
}
