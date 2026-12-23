namespace IVA.HotelManagement.Core.Enums;

/// <summary>Heritage KBS bildirim işlem türü — tekil ve toplu çağrılarda ortak.</summary>
public enum KbsOperation
{
    Entry = 0,   // Giriş bildirimi
    Exit = 1,    // Çıkış bildirimi
    Update = 2   // Giriş kaydını güncelleme (yalnızca giriş yapılmışsa)
}
