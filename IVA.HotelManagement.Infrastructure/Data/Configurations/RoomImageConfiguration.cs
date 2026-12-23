using IVA.HotelManagement.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IVA.HotelManagement.Infrastructure.Data.Configurations;

public class RoomImageConfiguration : IEntityTypeConfiguration<RoomImage>
{
    public void Configure(EntityTypeBuilder<RoomImage> builder)
    {
        builder.ToTable("RoomImages");

        builder.HasKey(ri => ri.Id);

        builder.HasOne(ri => ri.Room)
            .WithMany(r => r.Images)
            .HasForeignKey(ri => ri.RoomId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Property(ri => ri.FileName)
            .IsRequired()
            .HasMaxLength(500);

        builder.Property(ri => ri.FilePath)
            .IsRequired()
            .HasMaxLength(500);

        builder.Property(ri => ri.AltText)
            .HasMaxLength(200);

        builder.HasIndex(ri => new { ri.RoomId, ri.DisplayOrder });
    }
}