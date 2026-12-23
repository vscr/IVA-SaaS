using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>Heritage misafir profili (Faz 6.8b) — geçmiş, not, kara liste. Anahtar <c>GuestKey</c>.</summary>
public interface IGuestProfileService
{
    Task<PagedResult<GuestListItemDto>> ListAsync(GuestListQuery query);

    /// <summary>Rezervasyonun misafirinin profili; rezervasyon yoksa null.</summary>
    Task<GuestProfileDto?> GetByReservationAsync(int reservationId);

    /// <summary>Panel formu için: telefon/e-posta tanınan bir misafire ait mi? <paramref name="excludeReservationId"/> sayıma girmez.</summary>
    Task<GuestLookupDto> LookupAsync(string? phone, string? email, int? excludeReservationId);

    /// <summary>Not ve kara listeyi kaydeder (ikisi de boşsa satır silinir). Misafir tanınamıyorsa hata.</summary>
    Task<(bool Success, string? Error)> SaveAsync(int reservationId, string? note, bool isBlacklisted, string? actor);

    /// <summary>Verilen rezervasyonların misafir rozetleri (eski misafir, kara liste); rozetsiz kayıt sözlükte yoktur.</summary>
    Task<Dictionary<int, GuestBadge>> BadgesAsync(IEnumerable<int> reservationIds);

    /// <summary>Kara listedeki anahtarlar (listelerde rozet için).</summary>
    Task<HashSet<string>> BlacklistedKeysAsync();
}
