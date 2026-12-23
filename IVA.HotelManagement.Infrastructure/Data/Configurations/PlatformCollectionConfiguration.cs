using IVA.HotelManagement.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IVA.HotelManagement.Infrastructure.Data.Configurations;

public sealed class PlatformCollectionConfiguration : IEntityTypeConfiguration<PlatformCollection>
{
    public void Configure(EntityTypeBuilder<PlatformCollection> b)
    {
        b.HasKey(e => e.Id);
        b.HasAlternateKey(e => new { e.HotelId, e.Id });
        b.HasOne<Tenant>().WithMany().HasForeignKey(e => e.HotelId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<TenantSubscriptionChange>().WithMany().HasForeignKey(e => new { e.HotelId, e.SubscriptionRevision })
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne<PlatformCollection>().WithMany().HasForeignKey(e => new { e.HotelId, e.ReversalOfId })
            .HasPrincipalKey(e => new { e.HotelId, e.Id }).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(e => new { e.HotelId, e.OperationId }).IsUnique();
        b.HasIndex(e => new { e.HotelId, e.ReversalOfId }).IsUnique().HasFilter("\"ReversalOfId\" IS NOT NULL");
        b.HasIndex(e => new { e.HotelId, e.CreatedAtUtc, e.Id });
        b.Property(e => e.Amount).HasPrecision(18, 2);
        b.Property(e => e.Currency).HasMaxLength(3).IsRequired();
        b.Property(e => e.Method).HasConversion<string>().HasMaxLength(16);
        b.Property(e => e.Note).HasMaxLength(500).IsRequired();
        b.Property(e => e.ActorUserId).HasMaxLength(450).IsRequired();
        b.Property(e => e.ActorName).HasMaxLength(450).IsRequired();
        b.ToTable("PlatformCollections", t =>
        {
            t.HasCheckConstraint("CK_PlatformCollection_Amount", "(\"ReversalOfId\" IS NULL AND \"Amount\" > 0) OR (\"ReversalOfId\" IS NOT NULL AND \"Amount\" < 0 AND \"ReversalOfId\" <> \"Id\")");
            t.HasCheckConstraint("CK_PlatformCollection_Currency", "\"Currency\" = 'TRY'");
            t.HasCheckConstraint("CK_PlatformCollection_Method", "\"Method\" IN ('BankTransfer', 'Cash', 'Card', 'Other')");
            t.HasCheckConstraint("CK_PlatformCollection_Operation", "\"OperationId\" <> '00000000-0000-0000-0000-000000000000'::uuid");
        });
    }
}
