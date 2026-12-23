using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Web.Models;

public sealed record RoomCardViewModel(string Variant, RoomListDto? Room = null, int Count = 1,
    string? CountLabel = null, bool TaxesIncluded = false);
