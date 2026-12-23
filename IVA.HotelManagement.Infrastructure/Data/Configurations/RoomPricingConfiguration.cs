using IVA.HotelManagement.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IVA.HotelManagement.Infrastructure.Data.Configurations;

public class RoomPricingConfiguration : IEntityTypeConfiguration<RoomPricing>
{
    public void Configure(EntityTypeBuilder<RoomPricing> builder)
    {
        builder.ToTable("RoomPricings");

        builder.HasKey(rp => rp.Id);

        builder.HasOne(rp => rp.Room)
            .WithMany(r => r.RoomPricings)
            .HasForeignKey(rp => rp.RoomId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Property(rp => rp.Price)
            .HasColumnType("decimal(18,2)");

        builder.Property(rp => rp.SeasonName)
            .HasMaxLength(100);

        builder.HasIndex(rp => new { rp.RoomId, rp.StartDate, rp.EndDate });
    }
}