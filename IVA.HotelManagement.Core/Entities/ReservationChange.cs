namespace IVA.HotelManagement.Core.Entities;

/// <summary>
/// 05.10.2026 (Faz 6.3): rezervasyon değişiklik geçmişi. Her satır bir alanın bir kayıttaki değişimidir; aynı kayıtta
/// değişen alanlar aynı <see cref="BaseEntity.CreatedAt"/> ve <see cref="Actor"/>'ü taşır. Satırları yalnız
/// <c>ApplicationDbContext</c>'in SaveChanges kancası yazar (bkz. <c>ReservationHistoryCapture</c>); elle yazma.
/// Kişisel olmayan değerler kültürden bağımsız saklanır (tarih yyyy-MM-dd, tutar noktalı, enum adı,
/// tanım kodu, oda/acente kimliği); kişisel alanlarda yalnız var/yok işareti tutulur.
/// Ekrandaki metni <c>ReservationHistoryService</c> kurar.
/// </summary>
public class ReservationChange : BaseEntity
{
    public int ReservationId { get; set; }
    public Reservation Reservation { get; set; } = null!;

    /// <summary><see cref="Helpers.ReservationChangeFields"/>.</summary>
    public string Field { get; set; } = string.Empty;

    public string? OldValue { get; set; }
    public string? NewValue { get; set; }
    public const int ValueMaxLength = 500;

    /// <summary>Kullanıcı adı; oturumsuz web isteğinde "Misafir", arka planda "Sistem" ya da işin adı.</summary>
    public string? Actor { get; set; }
}
