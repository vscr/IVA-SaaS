using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>Tenant kapsamlı oda tipi yönetimi.</summary>
public interface IRoomTypeService
{
    Task<List<RoomTypeListItemDto>> GetAllAsync();

    /// <summary>Boş form (id = 0) ya da kayıtlı tip; çeviri satırları aktif dillerle doldurulur.</summary>
    Task<RoomTypeEditDto?> GetForEditAsync(int id);

    Task<List<RoomTypeRoomChoiceDto>> GetRoomChoicesAsync(int typeId);

    /// <summary>
    /// Tipi kaydeder ve oda bağlarını formdakiyle eşitler. Değişen her değer, o alanda hâlâ eski tip
    /// değerini taşıyan odalara uygulanır; farklı değerli oda korunur. <paramref name="applyToAll"/>
    /// tüm tip değerlerini seçili bütün odalara yazar.
    /// </summary>
    Task<RoomTypeSaveResult> SaveAsync(RoomTypeEditDto dto, bool applyToAll);

    /// <summary>
    /// Tipi olmayan odadan oda tipi oluşturur: tip odanın kayıtlı değerlerini (fiyat, kapasite, standart kişi, ek kişi,
    /// kahvaltı, yatak/manzara/alan, çeviriler) alır ve oda tipe bağlanır. Kayıt <see cref="SaveAsync"/> yolundan geçer.
    /// </summary>
    Task<RoomTypeSaveResult> CreateForRoomAsync(int roomId);

    /// <summary>
    /// Fiyatlar sayfasının gecelik fiyat tablosu (23.11.2026): oda tipi satırı tipin fiyat alanlarına ve tipin bütün odalarına,
    /// tipsiz oda satırı odanın kendi alanlarına yazılır. Önce bütün satırlar doğrulanır; biri hatalıysa hiçbiri yazılmaz.
    /// Kimlikler tenant filtresinden geçer (başka otelin tipi/odası bulunamaz). Channex mutasyon kilidi altında yazar.
    /// </summary>
    Task<NightlyPriceResult> SavePricesAsync(IReadOnlyList<NightlyPriceInput> rows);

    /// <summary>Tipi siler; odalar tipten ayrılır, değerleri korunur.</summary>
    Task<(bool Success, string? Error)> DeleteAsync(int id);

    Task<List<RoomTypeOptionDto>> GetOptionsAsync();
}
