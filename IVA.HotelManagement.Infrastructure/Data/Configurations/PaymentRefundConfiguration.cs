using IVA.HotelManagement.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IVA.HotelManagement.Infrastructure.Data.Configurations;

public class PaymentRefundConfiguration : IEntityTypeConfiguration<PaymentRefund>
{
    public void Configure(EntityTypeBuilder<PaymentRefund> builder)
    {
        builder.ToTable("PaymentRefunds");

        builder.HasKey(r => r.Id);

        builder.Property(r => r.Provider)
            .IsRequired()
            .HasMaxLength(50);

        builder.Property(r => r.ProviderPaymentId)
            .HasMaxLength(100);

        builder.Property(r => r.ProviderPaymentTransactionId)
            .HasMaxLength(100);

        builder.Property(r => r.Amount)
            .HasColumnType("decimal(18,2)");

        builder.Property(r => r.Currency)
            .IsRequired()
            .HasMaxLength(10)
            .HasDefaultValue("TRY");

        builder.Property(r => r.Type)
            .IsRequired()
            .HasMaxLength(20)
            .HasDefaultValue("Refund");

        builder.Property(r => r.Reason)
            .IsRequired()
            .HasMaxLength(30)
            .HasDefaultValue("OTHER");

        builder.Property(r => r.Description)
            .HasMaxLength(500);

        builder.Property(r => r.Status)
            .IsRequired()
            .HasMaxLength(20)
            .HasDefaultValue("Pending");

        builder.Property(r => r.ProviderReference)
            .HasMaxLength(100);

        builder.Property(r => r.ErrorMessage)
            .HasMaxLength(500);

        builder.Property(r => r.ResolvedBy)
            .HasMaxLength(100);

        builder.Property(r => r.CreatedBy)
            .HasMaxLength(100);

        builder.HasOne(r => r.Payment)
            .WithMany(p => p.Refunds)
            .HasForeignKey(r => r.PaymentId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(r => r.Reservation)
            .WithMany()
            .HasForeignKey(r => r.ReservationId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(r => r.PaymentId);
        builder.HasIndex(r => r.ReservationId);
        builder.HasIndex(r => new { r.ProviderPaymentId, r.Status });
    }
}
