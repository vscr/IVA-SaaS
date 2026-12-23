namespace IVA.HotelManagement.Core.Models;

/// <summary>Heritage: tek KBS çağrısının sonucu (100 = başarılı; mesajda belge no gizlenmiştir).</summary>
public sealed record KbsServiceResult(bool Success, int? ErrorCode, string Message);

/// <summary>
/// Heritage: toplu KBS işleminin özeti. Skipped: zaten bildirilmiş ya da işleme uygun olmayan (ör. giriş yokken çıkış) konaklayanlar.
/// </summary>
public sealed record KbsBulkResult(int Total, int Succeeded, int Skipped, int Failed, string? FirstError)
{
    public bool AllHandled => Failed == 0;
}
