using IVA.HotelManagement.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IVA.HotelManagement.Infrastructure.Data.Configurations;

public sealed class TenantConfiguration : IEntityTypeConfiguration<Tenant>
{
    public void Configure(EntityTypeBuilder<Tenant> builder)
    {
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Id).ValueGeneratedNever();
        builder.Property(t => t.Slug).HasMaxLength(63).IsRequired();
        builder.Property(t => t.Name).HasMaxLength(200).IsRequired();
        builder.Property(t => t.PackageName).HasMaxLength(100);
        builder.Property(t => t.AllowedModulesJson).HasColumnType("text").IsRequired().HasDefaultValue("[]");
        builder.Property(t => t.ChannexWebhookExternalId).HasMaxLength(36);
        builder.Property(t => t.ChannexWebhookPropertyId).HasMaxLength(36);
        builder.Property(t => t.ChannexWebhookCallbackUrl).HasMaxLength(500);
        builder.Property(t => t.ChannexWebhookLastError).HasMaxLength(1000);
        builder.Property(t => t.TimeZoneId).HasMaxLength(64).IsRequired().HasDefaultValue("Europe/Istanbul");
        // Existing hotels become Live; only the platform marks a hotel Demo.
        builder.Property(t => t.Kind).HasConversion<string>().HasMaxLength(16).IsRequired()
            .HasDefaultValue(TenantKind.Live).HasSentinel((TenantKind)0);
        builder.HasIndex(t => t.Slug).IsUnique();
    }
}

public sealed class TenantDeletionRecordConfiguration : IEntityTypeConfiguration<TenantDeletionRecord>
{
    public void Configure(EntityTypeBuilder<TenantDeletionRecord> builder)
    {
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).ValueGeneratedNever();
        builder.Property(r => r.Slug).HasMaxLength(63).IsRequired();
        builder.Property(r => r.Name).HasMaxLength(200).IsRequired();
        builder.Property(r => r.Kind).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(r => r.ActorUserId).HasMaxLength(450).IsRequired();
        builder.Property(r => r.ActorName).HasMaxLength(256).IsRequired();
        builder.Property(r => r.TableCountsJson).HasColumnType("text").IsRequired();
        builder.HasIndex(r => r.DeletedAtUtc);
    }
}

public sealed class TenantDomainConfiguration : IEntityTypeConfiguration<TenantDomain>
{
    public void Configure(EntityTypeBuilder<TenantDomain> builder)
    {
        builder.HasKey(d => d.Id);
        builder.Property(d => d.Host).HasMaxLength(253).IsRequired();
        builder.HasIndex(d => d.Host).IsUnique();
        // Business rule: at most one domain per tenant (a draft tenant may have none). Enforced in the
        // database so concurrent requests cannot create a second domain.
        builder.HasIndex(d => d.TenantId).IsUnique().HasDatabaseName("IX_TenantDomains_OneDomainPerTenant");
        builder.HasOne(d => d.Tenant).WithMany(t => t.Domains).HasForeignKey(d => d.TenantId).OnDelete(DeleteBehavior.Restrict);
    }
}

public sealed class TenantMembershipConfiguration : IEntityTypeConfiguration<TenantMembership>
{
    public void Configure(EntityTypeBuilder<TenantMembership> builder)
    {
        builder.HasKey(m => new { m.TenantId, m.UserId });
        builder.Property(m => m.UserId).HasMaxLength(450).IsRequired();
        builder.Property(m => m.Role).HasConversion<string>().HasMaxLength(32).IsRequired();
        // Business rule: at most one Owner per tenant. Role is stored as a string, so the partial unique
        // index filters on that value. Concurrent requests cannot create/promote a second Owner.
        builder.HasIndex(m => m.TenantId).IsUnique().HasFilter("\"Role\" = 'Owner'").HasDatabaseName("IX_TenantMemberships_OneOwnerPerTenant");
        builder.HasOne(m => m.Tenant).WithMany(t => t.Memberships).HasForeignKey(m => m.TenantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(m => m.User).WithMany().HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Restrict);
    }
}

public sealed class PaymentCredentialAuditConfiguration : IEntityTypeConfiguration<PaymentCredentialAudit>
{
    public void Configure(EntityTypeBuilder<PaymentCredentialAudit> builder)
    {
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Source).HasMaxLength(16).IsRequired();
        builder.Property(a => a.ActorUserId).HasMaxLength(450);
        builder.Property(a => a.ActorEmail).HasMaxLength(256).IsRequired();
        builder.Property(a => a.Environment).HasMaxLength(16).IsRequired();
        builder.Property(a => a.ApiKeyEnding).HasMaxLength(8);
        builder.HasIndex(a => a.OccurredAt);
    }
}

// ITenantOwned: TenantDataModel adds the TenantId column, query filter, Tenant FK, and rewrites the
// unique Section index into a composite (TenantId, Section).
public sealed class TenantIntegrationCredentialConfiguration : IEntityTypeConfiguration<TenantIntegrationCredential>
{
    public void Configure(EntityTypeBuilder<TenantIntegrationCredential> builder)
    {
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Section).HasMaxLength(64).IsRequired();
        builder.Property(c => c.ProtectedPayload).HasColumnType("text").IsRequired();
        builder.HasIndex(c => c.Section).IsUnique();
    }
}
