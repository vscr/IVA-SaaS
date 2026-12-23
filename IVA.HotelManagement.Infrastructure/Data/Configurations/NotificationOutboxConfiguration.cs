using IVA.HotelManagement.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IVA.HotelManagement.Infrastructure.Data.Configurations;

public sealed class NotificationOutboxConfiguration : IEntityTypeConfiguration<NotificationOutbox>
{
    public void Configure(EntityTypeBuilder<NotificationOutbox> builder)
    {
        builder.ToTable("NotificationOutbox");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Kind).HasConversion<string>().HasMaxLength(40).IsRequired();
        builder.Property(x => x.Status).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(x => x.IdempotencyKey).IsRequired().HasMaxLength(200);
        builder.Property(x => x.PayloadJson).HasColumnType("text");
        builder.Property(x => x.LastError).HasMaxLength(2000);

        // Enqueue-once guard. TenantDataModel rewrites this to (TenantId, IdempotencyKey).
        builder.HasIndex(x => x.IdempotencyKey).IsUnique();
        // Worker's per-tenant due query.
        builder.HasIndex(x => new { x.TenantId, x.Status, x.AvailableAt });
    }
}
