using IVA.HotelManagement.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IVA.HotelManagement.Infrastructure.Data.Configurations;

public sealed class TenantSubscriptionConfiguration : IEntityTypeConfiguration<TenantSubscription>
{
    public void Configure(EntityTypeBuilder<TenantSubscription> b)
    {
        b.HasKey(s => s.HotelId);
        b.HasOne<Tenant>().WithOne().HasForeignKey<TenantSubscription>(s => s.HotelId).OnDelete(DeleteBehavior.Restrict);
        b.Property(s => s.Fee).HasPrecision(18, 2);
        b.Property(s => s.State).HasConversion<string>().HasMaxLength(16);
        b.Property(s => s.Revision).IsConcurrencyToken();
        b.ToTable("TenantSubscriptions", t =>
        {
            t.HasCheckConstraint("CK_TenantSubscription_Period", "\"PeriodEnd\" >= \"PeriodStart\"");
            t.HasCheckConstraint("CK_TenantSubscription_Fee", "\"Fee\" >= 0");
            t.HasCheckConstraint("CK_TenantSubscription_State", "\"State\" IN ('Active', 'Suspended', 'Cancelled')");
            t.HasCheckConstraint("CK_TenantSubscription_Revision", "\"Revision\" > 0");
        });
    }
}

public sealed class TenantSubscriptionChangeConfiguration : IEntityTypeConfiguration<TenantSubscriptionChange>
{
    public void Configure(EntityTypeBuilder<TenantSubscriptionChange> b)
    {
        b.HasKey(c => new { c.HotelId, c.Revision });
        b.HasOne<TenantSubscription>().WithMany().HasForeignKey(c => c.HotelId).OnDelete(DeleteBehavior.Restrict);
        b.Property(c => c.ActorUserId).HasMaxLength(450).IsRequired();
        b.Property(c => c.ActorName).HasMaxLength(450).IsRequired();
        b.Property(c => c.Reason).HasMaxLength(500).IsRequired();
        b.Property(c => c.BeforeJson).HasMaxLength(2000);
        b.Property(c => c.AfterJson).HasMaxLength(2000).IsRequired();
    }
}
