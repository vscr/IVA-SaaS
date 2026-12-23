using IVA.HotelManagement.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IVA.HotelManagement.Infrastructure.Data.Configurations;

// Heritage tahsilat defteri (tenant kapsamlı). Satır silinmez; kasa geçmişi bozulmasın diye rezervasyon da silinemez.
public class PaymentEntryConfiguration : IEntityTypeConfiguration<PaymentEntry>
{
    public void Configure(EntityTypeBuilder<PaymentEntry> builder)
    {
        builder.ToTable("PaymentEntries");

        builder.HasKey(e => e.Id);

        builder.HasOne(e => e.Reservation)
            .WithMany(r => r.PaymentEntries)
            .HasForeignKey(e => e.ReservationId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.Payment)
            .WithMany()
            .HasForeignKey(e => e.PaymentId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Property(e => e.Date).HasColumnType("date");
        builder.Property(e => e.Amount).HasColumnType("decimal(18,2)");
        // Reservations.PaymentMethod gibi metin olarak saklanır (açılış satırları oradan kopyalanır).
        builder.Property(e => e.Method).HasConversion<string>().HasMaxLength(20);
        builder.Property(e => e.Note).HasMaxLength(PaymentEntry.NoteMaxLength);
        builder.Property(e => e.CreatedBy).HasMaxLength(100);

        builder.HasIndex(e => new { e.TenantId, e.Date });
        builder.HasIndex(e => new { e.TenantId, e.ReservationId });

        // Bir satır yalnız bir kez geri alınabilir (eşzamanlı iki "Geri al" ikinci kaydı reddeder).
        builder.HasIndex(e => new { e.TenantId, e.ReversesEntryId })
            .IsUnique()
            .HasFilter("\"ReversesEntryId\" IS NOT NULL");
    }
}
