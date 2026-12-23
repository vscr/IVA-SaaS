namespace IVA.HotelManagement.Core.Enums;

public enum NotificationOutboxKind
{
    NewReservation = 0,
    GroupReservation = 1,
    CheckInReminders = 2,
    ContactMessage = 3,
    GuestCancellation = 4,
    ChannexOutage = 5,
    StatusChanged = 6,
    AgencyCancellation = 7,
    ChannelSupport = 8
}

public enum NotificationOutboxStatus
{
    Pending = 0,
    Completed = 1,
    Failed = 2
}
