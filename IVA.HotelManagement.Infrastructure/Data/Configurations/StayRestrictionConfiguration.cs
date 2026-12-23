using IVA.HotelManagement.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IVA.HotelManagement.Infrastructure.Data.Configurations;

// Heritage: minimum konaklama kuralları (tenant kapsamlı; oda FK'si tenant ile birleşik).
public class StayRestrictionConfiguration : IEntityTypeConfiguration<StayRestriction>
{
    public void Configure(EntityTypeBuilder<StayRestriction> builder)
    {
        builder.ToTable("StayRestrictions");

        builder.HasKey(e => e.Id);

        // Sezon fiyatı gibi odanın ayarıdır: oda silinince kuralları da gider (RoomPricings ile aynı).
        builder.HasOne(e => e.Room)
            .WithMany()
            .HasForeignKey(e => e.RoomId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(e => new { e.TenantId, e.RoomId, e.StartDate });
    }
}
