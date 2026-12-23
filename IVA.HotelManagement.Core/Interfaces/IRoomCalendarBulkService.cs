using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>Fiyatlandırma sayfasının çok satırlı formu: sezon fiyatı, satışa kapat/aç, en az gece, giriş/çıkış kapat — tek kayıtta.</summary>
public interface IRoomCalendarBulkService
{
    /// <param name="replacingPricingIds">Fiyatlar sayfasında düzenlenen sezonun kayıtları (23.11.2026): aynı transaction'da silinir,
    /// yerine satırlar yazılır; çakışma denetiminde sayılmaz. Biri bulunamazsa (başka otel ya da silinmiş) hiçbir şey yazılmaz.</param>
    Task<BulkCalendarResult> ApplyAsync(IReadOnlyList<BulkCalendarRowDto> rows, bool replaceSeasons = false,
        IReadOnlyCollection<int>? replacingPricingIds = null);

    /// <summary>Onay özeti: <see cref="ApplyAsync"/> ile aynı doğrulama ve sayımlar, hiçbir şey yazmadan.</summary>
    Task<BulkCalendarPreview> PreviewAsync(IReadOnlyList<BulkCalendarRowDto> rows, bool replaceSeasons = false);
}
