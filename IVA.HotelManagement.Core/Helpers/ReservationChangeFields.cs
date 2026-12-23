namespace IVA.HotelManagement.Core.Helpers;

/// <summary>05.10.2026 (Faz 6.3): <see cref="Entities.ReservationChange.Field"/> değerleri.</summary>
public static class ReservationChangeFields
{
    public const string Created = "Created";
    public const string CheckIn = "CheckIn";
    public const string CheckOut = "CheckOut";
    public const string Room = "Room";
    public const string Adults = "Adults";
    public const string Children = "Children";
    public const string ChildAges = "ChildAges";
    public const string TotalPrice = "TotalPrice";
    public const string Currency = "Currency";
    public const string Status = "Status";
    public const string GuestName = "GuestName";
    public const string Phone = "Phone";
    public const string Email = "Email";
    public const string Passport = "Passport";
    public const string Source = "Source";
    public const string PaymentMethod = "PaymentMethod";
    public const string Notes = "Notes";
    public const string Agency = "Agency";
    public const string Invoice = "Invoice";
    public const string ExtraAdded = "ExtraAdded";
    public const string ExtraRemoved = "ExtraRemoved";
    /// <summary>Geçmişte ham değeri yerine yalnız var/yok işareti saklanan kişisel alanlar.</summary>
    public static readonly IReadOnlyList<string> Personal = [GuestName, Phone, Email, Notes];

    /// <summary>Pasaportta değer yerine yalnız var/yok işareti saklanır.</summary>
    public const string PresentMarker = "•";
}
