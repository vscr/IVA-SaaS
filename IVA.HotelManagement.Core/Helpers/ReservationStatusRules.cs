using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Helpers;

public static class ReservationStatusRules
{
    public static bool HoldsRoom(ReservationStatus status) =>
        status is not (ReservationStatus.Cancelled or ReservationStatus.NoShow);

    public static bool IsClosed(ReservationStatus status) =>
        status is ReservationStatus.Cancelled or ReservationStatus.CheckedOut or ReservationStatus.NoShow;

    public static string? NoShowError(ReservationStatus from, DateTime checkInDate, DateTime today)
    {
        if (from is not (ReservationStatus.Pending or ReservationStatus.Confirmed))
            return "Yalnız giriş yapmamış (bekleyen ya da onaylı) rezervasyon Gelmedi olarak işaretlenebilir.";
        if (checkInDate.Date > today.Date)
            return "Giriş günü gelmeden rezervasyon Gelmedi olarak işaretlenemez.";
        return null;
    }

    public static string? CheckInError(DateTime checkInDate, DateTime today) =>
        checkInDate.Date > today.Date ? "Önce tarihleri değiştirin." : null;

    public static decimal Revenue(ReservationStatus status, decimal totalPrice, decimal paidAmount) =>
        HoldsRoom(status) ? totalPrice : paidAmount;
}
