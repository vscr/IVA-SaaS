using IVA.HotelManagement.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IVA.HotelManagement.Infrastructure.Data.Configurations;

public class RoomConfiguration : IEntityTypeConfiguration<Room>
{
    public void Configure(EntityTypeBuilder<Room> builder)
    {
        builder.ToTable("Rooms");

        builder.HasKey(r => r.Id);

        builder.Property(r => r.RoomCode)
            .IsRequired()
            .HasMaxLength(10);

        builder.HasIndex(r => r.RoomCode)
            .IsUnique(); // Oda kodu tekil olmalı

        builder.Property(r => r.Name)
            .IsRequired()
            .HasMaxLength(100);

        builder.Property(r => r.Description)
            .HasMaxLength(4000);

        builder.Property(r => r.BasePrice)
            .HasColumnType("decimal(18,2)");

        builder.Property(r => r.ImageUrl)
            .HasMaxLength(250);
    }
}
