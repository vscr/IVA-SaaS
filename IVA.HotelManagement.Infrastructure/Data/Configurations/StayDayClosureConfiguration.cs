using IVA.HotelManagement.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IVA.HotelManagement.Infrastructure.Data.Configurations;

// Heritage: giriş/çıkış kapalı günler (tenant kapsamlı; oda FK'si tenant ile birleşik).
public class StayDayClosureConfiguration : IEntityTypeConfiguration<StayDayClosure>
{
    public void Configure(EntityTypeBuilder<StayDayClosure> builder)
    {
        builder.ToTable("StayDayClosures");

        builder.HasKey(e => e.Id);

        // Odanın ayarıdır: oda silinince günleri de gider (StayRestrictions ile aynı).
        builder.HasOne(e => e.Room)
            .WithMany()
            .HasForeignKey(e => e.RoomId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(e => new { e.TenantId, e.RoomId, e.Date }).IsUnique();
    }
}
