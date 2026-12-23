using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Services.Channels;

namespace IVA.HotelManagement.Web.Models;

// OTA revizyon detayı (Heritage kart düzeni): OTA'nın bildirdiği veri + yerel gelen kutusu satırının durumu.
public sealed class ChannexRevisionViewModel
{
    public required ChannelBookingRevision Row { get; init; }
    public required ChannexBookingData Booking { get; init; }
    /// <summary>Channex oda tipi kimliği → yerel oda tipi adı (bu otelin bağlantısındaki tipler).</summary>
    public Dictionary<string, string> RoomTypeTitles { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public TimeZoneInfo HotelTimeZone { get; init; } = TimeZoneInfo.Utc;

    public DateTime HotelTime(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), HotelTimeZone);
}
