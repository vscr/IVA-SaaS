using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Web.Models;

public sealed class AgencyPortalViewModel
{
    public DateTime Today { get; init; }
    public int MaxChildAge { get; init; }
    public int MaxChildren { get; init; }
    public int ApprovalHours { get; init; } = IVA.HotelManagement.Core.Helpers.AgencyApprovalTimeout.DefaultHours;
    public bool AutoConfirm { get; init; }
    public string Filter { get; init; } = "upcoming";
    public IReadOnlyList<AgencyReservationListDto> Reservations { get; set; } = [];
    public IReadOnlyList<RoomListDto> EditRooms { get; set; } = [];
    public IReadOnlyList<ActiveRatePlan> EditPlans { get; set; } = [];

    public static bool CanEdit(AgencyReservationListDto reservation) =>
        reservation.Status is nameof(ReservationStatus.Pending) or nameof(ReservationStatus.Confirmed);

    public static string StatusLabel(ReservationStatus status) => status switch
    {
        ReservationStatus.Pending => "Onay bekliyor",
        ReservationStatus.Confirmed => "Onaylandı",
        ReservationStatus.CheckedIn => "Konaklıyor",
        ReservationStatus.CheckedOut => "Tamamlandı",
        ReservationStatus.Cancelled => "İptal",
        ReservationStatus.NoShow => "Gelmedi",
        _ => status.ToString()
    };
}
