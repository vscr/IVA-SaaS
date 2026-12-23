namespace IVA.HotelManagement.Core.DTOs;

/// <summary>Yayındaki SEO durumunu özetler — SEO Kontrol paneli bu veriyle çizilir.</summary>
public class SeoStatusDto
{
    public string SiteBaseUrl { get; set; } = string.Empty;
    public string SitemapUrl { get; set; } = string.Empty;
    public string RobotsUrl { get; set; } = string.Empty;
    public string ActiveLanguages { get; set; } = string.Empty;

    public List<SeoGroup> Groups { get; set; } = new();
    public List<SeoRoomIssue> RoomIssues { get; set; } = new();

    public int TotalChecks => Groups.Sum(g => g.Checks.Count);
    public int CompletedChecks => Groups.Sum(g => g.Checks.Count(c => c.Ok));
    public int MissingCount => TotalChecks - CompletedChecks;
    public int Percent => TotalChecks == 0 ? 100 : (int)System.Math.Round(100.0 * CompletedChecks / TotalChecks);
}

public class SeoGroup
{
    public string Title { get; set; } = string.Empty;
    public string Icon { get; set; } = "bi-check2-square";
    public string Description { get; set; } = string.Empty;
    public List<SeoCheck> Checks { get; set; } = new();
}

public class SeoCheck
{
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool Ok { get; set; }
    /// <summary>Eksik olduğunda gösterilecek buton etiketi (ör. "Site Ayarları").</summary>
    public string? ActionLabel { get; set; }
    public string? ActionUrl { get; set; }
    /// <summary>Bağlantı yeni sekmede mi açılsın (sitemap/robots gibi dış URL'ler).</summary>
    public bool IsExternal { get; set; }
    /// <summary>Manuel takip amaçlı (Google tarafında tamamlanır) uyarısı gösterilsin mi.</summary>
    public bool ManualNote { get; set; }
}

public class SeoRoomIssue
{
    public int RoomId { get; set; }
    public string RoomCode { get; set; } = string.Empty;
    public string RoomName { get; set; } = string.Empty;
    public bool DescriptionMissing { get; set; }
    public bool ImageMissing { get; set; }
}
