namespace IVA.HotelManagement.Core.Entities;

// Yarı otomatik kurulum durumu. Satırları sunucudaki kurulum ajanı (scripts/linux/deploy-agent.py) yazar;
// web uygulaması yalnız okur ve platform sahibinin onayıyla Available → Approved (ve onay geri alma) yapar.
public enum ReleaseCandidateStatus
{
    Available = 1, Approved = 2, Installing = 3, Installed = 4, Failed = 5, RolledBack = 6, Rejected = 7, Superseded = 8, Expired = 9
}

// GitHub Actions'ın master için test edip paketlediği bir sürüm (platform geneli, otele bağlı değil). Otel
// export/restore kapsamı dışında. GitHub'a web uygulaması hiç bağlanmaz; ajan meta veriyi CI paketinden okur.
public sealed class ReleaseCandidate
{
    public const int CommitMessageMax = 200, ChangedFilesMax = 4000, MigrationNamesMax = 4000, MigrationNameMax = 150,
        ArtifactNameMax = 200, ActorMax = 256, ResultMessageMax = 1000;

    public Guid Id { get; set; } = Guid.NewGuid();
    public string CommitSha { get; set; } = "";
    public string CommitMessage { get; set; } = "";
    public DateTime CommittedAtUtc { get; set; }
    public int ChangedFileCount { get; set; }
    // En fazla 50 dosya yolu, satır başına bir tane.
    public string ChangedFiles { get; set; } = "";
    public int TestsPassed { get; set; }
    public int TestsTotal { get; set; }
    // Canlı veritabanında uygulanmamış migration var mı (ajan her keşif turunda yeniler).
    public bool HasNewMigrations { get; set; }
    public string MigrationNames { get; set; } = "";
    public int MigrationCount { get; set; }
    public string? LastMigration { get; set; }
    public string ArtifactName { get; set; } = "";
    public long GitHubRunId { get; set; }
    public DateTime DiscoveredAtUtc { get; set; }
    public ReleaseCandidateStatus Status { get; set; } = ReleaseCandidateStatus.Available;
    public string? ApprovedByUserId { get; set; }
    public string? ApprovedByName { get; set; }
    public DateTime? ApprovedAtUtc { get; set; }
    // Canlıdan eski bir commit "eski sürüme dön" yazılarak onaylandı.
    public bool RollbackConfirmed { get; set; }
    public DateTime? StartedAtUtc { get; set; }
    public string? ResultMessage { get; set; }
    public DateTime? FinishedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
