using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IVA.HotelManagement.Infrastructure.Data.Configurations;

public class ReservationConfiguration : IEntityTypeConfiguration<Reservation>
{
    public void Configure(EntityTypeBuilder<Reservation> builder)
    {
        builder.ToTable("Reservations");

        builder.HasKey(r => r.Id);
        // A callback must not overwrite a concurrent payment, price change or cancellation.
        builder.Property(r => r.PaidAmount).IsConcurrencyToken();
        builder.Property(r => r.TotalPrice).IsConcurrencyToken();
        builder.Property(r => r.Status).IsConcurrencyToken();

        // Oda ilişkisi
        builder.HasOne(r => r.Room)
            .WithMany(room => room.Reservations)
            .HasForeignKey(r => r.RoomId)
            .OnDelete(DeleteBehavior.Restrict); // Oda silinirse rezervasyonlar korunsun

        // Misafir bilgileri
        builder.Property(r => r.GuestName)
            .IsRequired()
            .HasMaxLength(150);

        builder.Property(r => r.GuestPhone)
            .HasMaxLength(20);

        builder.Property(r => r.GuestEmail)
            .HasMaxLength(150);

        builder.Property(r => r.ChildCount)
            .HasDefaultValue(0);

        // Para alanları
        builder.Property(r => r.TotalPrice)
            .HasColumnType("decimal(18,2)");

        builder.Property(r => r.PaidAmount)
            .HasColumnType("decimal(18,2)");

        // Dondurulan ön ödeme (Heritage iptal koşulu)
        builder.Property(r => r.PrepaymentAmount)
            .HasColumnType("decimal(18,2)");

        builder.Property(r => r.Currency)
            .HasMaxLength(10)
            .HasDefaultValue("TL");

        // Enum'lar string olarak sakla (okunabilirlik için)
        builder.Property(r => r.Source)
            .HasConversion<string>()
            .HasMaxLength(20);

        builder.Property(r => r.PaymentMethod)
            .HasConversion<string>()
            .HasMaxLength(20);

        builder.Property(r => r.Status)
            .HasConversion<string>()
            .HasMaxLength(20)
            .HasDefaultValue(ReservationStatus.Pending);

        builder.Property(r => r.Notes)
            .HasMaxLength(1000);

        // NightCount, RemainingBalance, IsFullyPaid → computed property, DB'de saklanmaz
        builder.Ignore(r => r.NightCount);
        builder.Ignore(r => r.TotalGuestCount);
        builder.Ignore(r => r.RemainingBalance);
        builder.Ignore(r => r.IsFullyPaid);

        // Tarih çakışma kontrolü için composite index
        builder.HasIndex(r => new { r.RoomId, r.CheckInDate, r.CheckOutDate });
        // Keep the unfiltered FK index: the owned-UID index does not cover legacy/manual rows.
        builder.HasIndex(r => new { r.TenantId, r.RoomId });
        builder.HasIndex(r => new { r.TenantId, r.RoomId, r.ImportOwner, r.ExternalId })
            .IsUnique()
            .HasFilter("\"ImportOwner\" IS NOT NULL AND \"ExternalId\" IS NOT NULL");
    }
}
