using IVA.HotelManagement.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IVA.HotelManagement.Infrastructure.Data.Configurations;

public class PaymentConfiguration : IEntityTypeConfiguration<Payment>
{
    public void Configure(EntityTypeBuilder<Payment> builder)
    {
        builder.ToTable("Payments");

        builder.HasKey(p => p.Id);
        builder.Property(p => p.Status).IsConcurrencyToken();

        builder.Property(p => p.Amount)
            .HasColumnType("decimal(18,2)");

        builder.Property(p => p.RefundedAmount)
            .HasColumnType("decimal(18,2)");

        builder.Property(p => p.Provider)
            .IsRequired()
            .HasMaxLength(50);

        builder.Property(p => p.ProviderTransactionId)
            .HasMaxLength(100);

        builder.Property(p => p.ProviderPaymentTransactionId)
            .HasMaxLength(100);

        builder.Property(p => p.ConversationId)
            .IsRequired()
            .HasMaxLength(100);

        builder.Property(p => p.Currency)
            .HasMaxLength(10)
            .HasDefaultValue("TRY");

        builder.Property(p => p.Status)
            .IsRequired()
            .HasMaxLength(20)
            .HasDefaultValue("Pending");

        builder.Property(p => p.RefundStatus)
            .IsRequired()
            .HasMaxLength(20)
            .HasDefaultValue("None");

        builder.Property(p => p.ErrorMessage)
            .HasMaxLength(500);

        builder.HasOne(p => p.Reservation)
            .WithMany(r => r.Payments)
            .HasForeignKey(p => p.ReservationId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasMany(p => p.Refunds)
            .WithOne(r => r.Payment)
            .HasForeignKey(r => r.PaymentId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(p => p.ReservationId);
        builder.HasIndex(p => p.ConversationId).IsUnique();
        builder.HasIndex(p => new { p.Provider, p.ProviderTransactionId }).IsUnique()
            .HasFilter("\"ProviderTransactionId\" IS NOT NULL");
    }
}
