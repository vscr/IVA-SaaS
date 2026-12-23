using IVA.HotelManagement.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IVA.HotelManagement.Infrastructure.Data.Configurations;

public sealed class ReleaseCandidateConfiguration : IEntityTypeConfiguration<ReleaseCandidate>
{
    public void Configure(EntityTypeBuilder<ReleaseCandidate> b)
    {
        b.HasKey(e => e.Id);
        b.Property(e => e.CommitSha).HasMaxLength(40).IsFixedLength().IsRequired();
        b.Property(e => e.CommitMessage).HasMaxLength(ReleaseCandidate.CommitMessageMax).IsRequired();
        b.Property(e => e.ChangedFiles).HasMaxLength(ReleaseCandidate.ChangedFilesMax).IsRequired();
        b.Property(e => e.MigrationNames).HasMaxLength(ReleaseCandidate.MigrationNamesMax).IsRequired();
        b.Property(e => e.LastMigration).HasMaxLength(ReleaseCandidate.MigrationNameMax);
        b.Property(e => e.ArtifactName).HasMaxLength(ReleaseCandidate.ArtifactNameMax).IsRequired();
        b.Property(e => e.Status).HasConversion<string>().HasMaxLength(16);
        b.Property(e => e.ApprovedByUserId).HasMaxLength(ReleaseCandidate.ActorMax);
        b.Property(e => e.ApprovedByName).HasMaxLength(ReleaseCandidate.ActorMax);
        b.Property(e => e.ResultMessage).HasMaxLength(ReleaseCandidate.ResultMessageMax);
        b.HasIndex(e => e.CommitSha).IsUnique();
        b.HasIndex(e => e.CommittedAtUtc);
        // Aynı anda en fazla bir onaylı ve bir kuruluyor satırı; tek etkin kurulum kuralının kodu
        // ReleaseCandidateService.ApproveAsync'tedir (advisory lock), bu indeks son savunma hattıdır.
        b.HasIndex(e => e.Status).IsUnique().HasFilter("\"Status\" IN ('Approved', 'Installing')")
            .HasDatabaseName("IX_ReleaseCandidates_SingleActive");
        b.ToTable("ReleaseCandidates", t =>
        {
            t.HasCheckConstraint("CK_ReleaseCandidate_CommitSha", "\"CommitSha\" ~ '^[0-9a-f]{40}$'");
            t.HasCheckConstraint("CK_ReleaseCandidate_Status",
                "\"Status\" IN ('Available', 'Approved', 'Installing', 'Installed', 'Failed', 'RolledBack', 'Rejected', 'Superseded', 'Expired')");
            t.HasCheckConstraint("CK_ReleaseCandidate_Tests", "\"TestsPassed\" >= 0 AND \"TestsTotal\" >= \"TestsPassed\"");
            t.HasCheckConstraint("CK_ReleaseCandidate_Approval",
                "\"Status\" NOT IN ('Approved', 'Installing') OR (\"ApprovedByUserId\" IS NOT NULL AND \"ApprovedAtUtc\" IS NOT NULL)");
        });
    }
}
