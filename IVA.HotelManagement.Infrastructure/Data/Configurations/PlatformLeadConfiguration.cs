using IVA.HotelManagement.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IVA.HotelManagement.Infrastructure.Data.Configurations;

public sealed class PlatformLeadConfiguration : IEntityTypeConfiguration<PlatformLead>
{
    public void Configure(EntityTypeBuilder<PlatformLead> b)
    {
        b.HasKey(e => e.Id);
        b.Property(e => e.Name).HasMaxLength(PlatformLead.NameMax).IsRequired();
        b.Property(e => e.HotelName).HasMaxLength(PlatformLead.HotelNameMax).IsRequired();
        b.Property(e => e.Email).HasMaxLength(PlatformLead.EmailMax).IsRequired();
        b.Property(e => e.Phone).HasMaxLength(PlatformLead.PhoneMax);
        b.Property(e => e.Message).HasMaxLength(PlatformLead.MessageMax).IsRequired();
        b.Property(e => e.ConsentTextVersion).HasMaxLength(PlatformLead.ConsentTextVersionMax);
        b.Property(e => e.SourcePage).HasMaxLength(PlatformLead.SourcePageMax);
        b.Property(e => e.Status).HasConversion<string>().HasMaxLength(16);
        b.Property(e => e.Notes).HasMaxLength(PlatformLead.NotesMax).IsRequired();
        b.Property(e => e.UpdatedBy).HasMaxLength(PlatformLead.ActorMax);
        b.Property(e => e.IdempotencyKey).HasMaxLength(PlatformLead.IdempotencyKeyMax);
        b.Property(e => e.ContentHash).HasMaxLength(64).IsFixedLength().IsRequired();
        b.HasIndex(e => e.IdempotencyKey).IsUnique().HasFilter("\"IdempotencyKey\" IS NOT NULL");
        b.HasIndex(e => new { e.ContentHash, e.ReceivedAtUtc });
        b.HasIndex(e => new { e.Status, e.ReceivedAtUtc });
        b.HasIndex(e => e.ReceivedAtUtc);
        b.ToTable("PlatformLeads", t =>
        {
            t.HasCheckConstraint("CK_PlatformLead_Consent", "\"Consent\"");
            t.HasCheckConstraint("CK_PlatformLead_Status", "\"Status\" IN ('New', 'Contacted', 'Closed', 'Invalid')");
            t.HasCheckConstraint("CK_PlatformLead_RoomCount", "\"RoomCount\" IS NULL OR (\"RoomCount\" BETWEEN 1 AND 10000)");
        });
    }
}
