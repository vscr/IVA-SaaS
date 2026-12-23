using IVA.HotelManagement.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IVA.HotelManagement.Infrastructure.Data.Configurations;

// 05.10.2026 (Faz 6.3): rezervasyon değişiklik geçmişi.
public class ReservationChangeConfiguration : IEntityTypeConfiguration<ReservationChange>
{
    public void Configure(EntityTypeBuilder<ReservationChange> builder)
    {
        builder.ToTable("ReservationChanges");

        builder.HasKey(e => e.Id);

        // Rezervasyon tüm giriş yollarından silinebilir; geçmişi de aynı anda silinir.
        builder.HasOne(e => e.Reservation)
            .WithMany()
            .HasForeignKey(e => e.ReservationId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Property(e => e.Field).IsRequired().HasMaxLength(30);
        builder.Property(e => e.OldValue).HasMaxLength(ReservationChange.ValueMaxLength);
        builder.Property(e => e.NewValue).HasMaxLength(ReservationChange.ValueMaxLength);
        builder.Property(e => e.Actor).HasMaxLength(100);

        builder.HasIndex(e => e.ReservationId);
    }
}
