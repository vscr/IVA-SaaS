namespace IVA.HotelManagement.Core.DTOs;

// 24.09.2026: Sezon bazlı iptal/ön ödeme koşulu.

public class CancellationPolicyDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public int FreeCancellationDays { get; set; }
    public int PrepaymentNights { get; set; }
    public string? Note { get; set; }
    public bool IsActive { get; set; } = true;
    public int SortOrder { get; set; }
    /// <summary>04.10.2026: varsayılan dil dışındaki diller (pasifler dahil) için ad ve not.</summary>
    public List<CancellationPolicyTranslationInput> Translations { get; set; } = new();
}

public class CancellationPolicyTranslationInput
{
    public string LangCode { get; set; } = string.Empty;
    public string LangName { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? Note { get; set; }
}

/// <summary>Otel geneli (sezona bağlı olmayan) koşullar — panelde tek formda düzenlenir.</summary>
public class CancellationPolicyGeneralDto
{
    public int DefaultFreeDays { get; set; }
    public int DefaultPrepaymentNights { get; set; }
    public int GroupThreshold { get; set; }
    public int GroupFreeDays { get; set; }
    public int GroupPartialDays { get; set; }
    public string? GroupCompensationText { get; set; }
    public int NoShowMaxNights { get; set; }
    public string? ExtraNote { get; set; }
    /// <summary>04.10.2026: notun diğer dillerdeki karşılığı (Name kullanılmaz); boşsa Türkçe not gösterilir.</summary>
    public List<CancellationPolicyTranslationInput> ExtraNoteTranslations { get; set; } = new();
}

/// <summary>
/// Belirli bir tarih + misafir sayısı için geçerli koşul. Misafire gösterilen ve
/// rezervasyon anında dondurulan hal.
/// </summary>
public class ResolvedCancellationPolicyDto
{
    /// <summary>Koşulun kayıtlı (Türkçe) adı — rezervasyona ve panele bu yazılır.</summary>
    public string PolicyName { get; set; } = string.Empty;
    /// <summary>04.10.2026: misafire gösterilen ad (istek dilinde); sezon adı çevrilmemişse genel "sezon koşulları" etiketi.</summary>
    public string DisplayName { get; set; } = string.Empty;
    public int FreeCancellationDays { get; set; }
    public DateTime FreeCancellationUntil { get; set; }
    public bool FreeCancellationAlreadyPassed { get; set; }
    public bool IsGroup { get; set; }

    public int PrepaymentNights { get; set; }
    /// <summary>Konaklama süresine göre kırpılmış gece sayısı (3 gecelik ön ödeme, 2 gecelik konaklama → 2).</summary>
    public int EffectivePrepaymentNights { get; set; }
    /// <summary>Ön ödeme tutarı — ilk N gecenin gerçek oda fiyatı (ek hizmetler hariç). Bilinmiyorsa null.</summary>
    public decimal? PrepaymentAmount { get; set; }

    public string? SeasonNote { get; set; }
    public string? ExtraNote { get; set; }

    // Grup ve no-show bilgisi yalnızca METİN üretmek için taşınır; sistem tazminat hesaplamaz.
    public int GroupThreshold { get; set; }
    public int GroupFreeDays { get; set; }
    public int GroupPartialDays { get; set; }
    public string? GroupCompensationText { get; set; }
    public int NoShowMaxNights { get; set; }
}
