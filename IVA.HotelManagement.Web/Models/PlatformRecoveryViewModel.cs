using IVA.HotelManagement.Infrastructure.Services.Recovery;
using IVA.HotelManagement.Web.Services;

namespace IVA.HotelManagement.Web.Models;

public sealed class PlatformRecoveryViewModel
{
    public string[] Cases { get; set; } = [];
    public string? CaseId { get; set; }
    public bool OfflineCopyAcknowledged { get; set; }
    public TenantRecoveryOperatorResult? Result { get; set; }
    public string Outcome => Result?.Evidence?.State switch
    {
        TenantRecoveryEvidenceState.CompletedArchiveVerified => "Arşiv ve güncel durum tutarlı",
        TenantRecoveryEvidenceState.PendingArchiveVerified => "Yarım işlem tutarlı; arşiv tamamlanmamış",
        TenantRecoveryEvidenceState.ManualReviewRequired => "Manuel inceleme gerekli",
        _ => Result?.Current?.State switch
        {
            TenantRestoreObservedState.CommittedDataAndFilesMatch => "Kaydedilmiş veri ve dosyalar eşleşiyor",
            TenantRestoreObservedState.EmptyDataWithPublishedFiles => "Boş hedefte yayımlanmış dosyalar var",
            TenantRestoreObservedState.EmptyDataWithStagedFiles => "Boş hedefte özel alanda dosyalar var",
            _ => "Manuel inceleme gerekli"
        }
    };
}
