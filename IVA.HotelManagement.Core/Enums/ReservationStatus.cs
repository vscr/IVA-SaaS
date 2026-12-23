namespace IVA.HotelManagement.Core.Enums;

public enum ReservationStatus
{
    Pending = 0,      // Onay bekliyor
    Confirmed = 1,    // Onaylandı
    CheckedIn = 2,    // Giriş yapıldı
    CheckedOut = 3,   // Çıkış yapıldı
    Cancelled = 4,    // İptal edildi
    NoShow = 5        // Gelmedi; odayı tutmaz
}
