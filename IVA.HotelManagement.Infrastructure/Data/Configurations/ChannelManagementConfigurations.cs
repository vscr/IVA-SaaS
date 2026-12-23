using IVA.HotelManagement.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IVA.HotelManagement.Infrastructure.Data.Configurations;

public sealed class ChannexSyncStateConfiguration : IEntityTypeConfiguration<ChannexSyncState>
{
    public void Configure(EntityTypeBuilder<ChannexSyncState> builder)
    {
        builder.HasKey(x => x.Id);
        builder.HasIndex(x => x.ChannelConnectionId).IsUnique();
        builder.Property(x => x.PlannedInventoryJson).HasColumnType("text");
        builder.Property(x => x.LastReadbackError).HasMaxLength(2000);
        builder.HasOne(x => x.ChannelConnection).WithMany().HasForeignKey(x => x.ChannelConnectionId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class ChannelConnectionConfiguration : IEntityTypeConfiguration<ChannelConnection>
{
    public void Configure(EntityTypeBuilder<ChannelConnection> builder)
    {
        builder.ToTable("ChannelConnections");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.ProviderCode).IsRequired().HasMaxLength(50);
        builder.Property(x => x.DisplayName).IsRequired().HasMaxLength(100);
        builder.Property(x => x.ApiBaseUrl).IsRequired().HasMaxLength(250);
        builder.Property(x => x.ProtectedApiKey).HasMaxLength(4000);
        builder.Property(x => x.LastError).HasMaxLength(2000);
        builder.HasIndex(x => new { x.ProviderCode, x.DisplayName }).IsUnique();
    }
}

public sealed class ChannelPropertyMappingConfiguration : IEntityTypeConfiguration<ChannelPropertyMapping>
{
    public void Configure(EntityTypeBuilder<ChannelPropertyMapping> builder)
    {
        builder.ToTable("ChannelPropertyMappings");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.LocalPropertyKey).IsRequired().HasMaxLength(100);
        builder.Property(x => x.ExternalPropertyId).IsRequired().HasMaxLength(100);
        builder.Property(x => x.PropertyName).IsRequired().HasMaxLength(200);

        builder.HasOne(x => x.ChannelConnection)
            .WithMany(x => x.Properties)
            .HasForeignKey(x => x.ChannelConnectionId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(x => new { x.ChannelConnectionId, x.LocalPropertyKey }).IsUnique();
        builder.HasIndex(x => new { x.ChannelConnectionId, x.ExternalPropertyId }).IsUnique();
    }
}

public sealed class ChannelRoomMappingConfiguration : IEntityTypeConfiguration<ChannelRoomMapping>
{
    public void Configure(EntityTypeBuilder<ChannelRoomMapping> builder)
    {
        builder.ToTable("ChannelRoomMappings");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.ExternalRoomTypeId).IsRequired().HasMaxLength(100);

        builder.HasOne(x => x.ChannelPropertyMapping)
            .WithMany(x => x.RoomMappings)
            .HasForeignKey(x => x.ChannelPropertyMappingId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(x => x.Room)
            .WithMany()
            .HasForeignKey(x => x.RoomId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(x => new { x.ChannelPropertyMappingId, x.RoomId }).IsUnique();
        builder.HasIndex(x => new { x.ChannelPropertyMappingId, x.ExternalRoomTypeId }).IsUnique();
    }
}

public sealed class ChannelRoomTypeConfiguration : IEntityTypeConfiguration<ChannelRoomType>
{
    public void Configure(EntityTypeBuilder<ChannelRoomType> builder)
    {
        builder.ToTable("ChannelRoomTypes");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).IsRequired().HasMaxLength(100);
        builder.Property(x => x.Title).IsRequired().HasMaxLength(200);
        builder.Property(x => x.ExternalRoomTypeId).HasMaxLength(100);
        builder.Property(x => x.ExternalRatePlanId).HasMaxLength(100);
        builder.Property(x => x.RatePlanDisplayName).HasMaxLength(200);
        builder.Property(x => x.RoomTypeCreatePending).HasDefaultValue(false);
        builder.Property(x => x.RatePlanCreatePending).HasDefaultValue(false);

        builder.HasOne(x => x.ChannelPropertyMapping)
            .WithMany(x => x.RoomTypes)
            .HasForeignKey(x => x.ChannelPropertyMappingId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(x => new { x.ChannelPropertyMappingId, x.Code }).IsUnique();
    }
}

/// <summary>OTA'da satılan IVA fiyat planının oda tipi başına Channex karşılığı (Standart plan ChannelRoomType üzerinde kalır).</summary>
public sealed class ChannelRoomTypeRatePlanConfiguration : IEntityTypeConfiguration<ChannelRoomTypeRatePlan>
{
    public void Configure(EntityTypeBuilder<ChannelRoomTypeRatePlan> builder)
    {
        builder.ToTable("ChannelRoomTypeRatePlans");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.ExternalRatePlanId).HasMaxLength(100);
        builder.Property(x => x.Title).HasMaxLength(255);
        builder.Property(x => x.MealType).HasMaxLength(40);
        builder.Property(x => x.CreatePending).HasDefaultValue(false);
        builder.Property(x => x.CreateSignature).HasMaxLength(400);

        builder.HasOne(x => x.ChannelRoomType)
            .WithMany()
            .HasForeignKey(x => x.ChannelRoomTypeId)
            .OnDelete(DeleteBehavior.Cascade);

        // RatePlanId bilerek yabancı anahtar değildir: plan silinse de uzak kimlik korunur ve plan kapalı (stop_sell) gönderilir.
        builder.HasIndex(x => new { x.ChannelRoomTypeId, x.RatePlanId }).IsUnique();
        builder.HasIndex(x => x.ExternalRatePlanId);
    }
}

public sealed class ChannelStayRestrictionConfiguration : IEntityTypeConfiguration<ChannelStayRestriction>
{
    public void Configure(EntityTypeBuilder<ChannelStayRestriction> builder)
    {
        builder.ToTable("ChannelStayRestrictions");
        builder.HasKey(x => x.Id);
        builder.HasOne(x => x.ChannelRoomType).WithMany().HasForeignKey(x => x.ChannelRoomTypeId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(x => new { x.ChannelRoomTypeId, x.StartDate, x.EndDate });
        builder.ToTable(t => t.HasCheckConstraint("CK_ChannelStayRestrictions_Dates", "\"EndDate\" >= \"StartDate\""));
        builder.ToTable(t => t.HasCheckConstraint("CK_ChannelStayRestrictions_MinStay", "\"MinStayArrival\" >= 1"));
    }
}

public sealed class ChannelRoomTypeMemberConfiguration : IEntityTypeConfiguration<ChannelRoomTypeMember>
{
    public void Configure(EntityTypeBuilder<ChannelRoomTypeMember> builder)
    {
        builder.ToTable("ChannelRoomTypeMembers");
        builder.HasKey(x => x.Id);

        builder.HasOne(x => x.ChannelRoomType)
            .WithMany(x => x.Members)
            .HasForeignKey(x => x.ChannelRoomTypeId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(x => x.Room)
            .WithMany()
            .HasForeignKey(x => x.RoomId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(x => new { x.ChannelRoomTypeId, x.RoomId }).IsUnique();
        builder.HasIndex(x => x.RoomId);
    }
}

public sealed class ChannelRatePlanMappingConfiguration : IEntityTypeConfiguration<ChannelRatePlanMapping>
{
    public void Configure(EntityTypeBuilder<ChannelRatePlanMapping> builder)
    {
        builder.ToTable("ChannelRatePlanMappings");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.LocalRatePlanCode).IsRequired().HasMaxLength(50);
        builder.Property(x => x.ExternalRatePlanId).IsRequired().HasMaxLength(100);
        builder.Property(x => x.DisplayName).IsRequired().HasMaxLength(200);

        builder.HasOne(x => x.ChannelRoomMapping)
            .WithMany(x => x.RatePlanMappings)
            .HasForeignKey(x => x.ChannelRoomMappingId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(x => new { x.ChannelRoomMappingId, x.LocalRatePlanCode }).IsUnique();
        builder.HasIndex(x => new { x.ChannelRoomMappingId, x.ExternalRatePlanId }).IsUnique();
    }
}

public sealed class ChannelBookingRevisionConfiguration : IEntityTypeConfiguration<ChannelBookingRevision>
{
    public void Configure(EntityTypeBuilder<ChannelBookingRevision> builder)
    {
        builder.ToTable("ChannelBookingRevisions");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.ExternalRevisionId).IsRequired().HasMaxLength(100);
        builder.Property(x => x.ExternalBookingId).IsRequired().HasMaxLength(100);
        builder.Property(x => x.UniqueBookingId).IsRequired().HasMaxLength(200);
        builder.Property(x => x.OtaReservationCode).HasMaxLength(100);
        builder.Property(x => x.ChannelCode).IsRequired().HasMaxLength(20);
        builder.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(x => x.PayloadHash).HasMaxLength(128);
        builder.Property(x => x.LastError).HasMaxLength(2000);
        builder.Property(x => x.OtaChannel).HasMaxLength(30);

        builder.HasOne(x => x.ChannelConnection)
            .WithMany(x => x.BookingRevisions)
            .HasForeignKey(x => x.ChannelConnectionId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(x => x.Reservation)
            .WithMany()
            .HasForeignKey(x => x.ReservationId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasIndex(x => new { x.ChannelConnectionId, x.ExternalRevisionId }).IsUnique();
        builder.HasIndex(x => new { x.ChannelConnectionId, x.UniqueBookingId });
        builder.HasIndex(x => new { x.ChannelConnectionId, x.AcknowledgedAt });
        builder.HasIndex(x => new { x.ChannelConnectionId, x.OtaChannel, x.ProcessedAt });
    }
}

public sealed class ChannelSyncOutboxConfiguration : IEntityTypeConfiguration<ChannelSyncOutbox>
{
    public void Configure(EntityTypeBuilder<ChannelSyncOutbox> builder)
    {
        builder.ToTable("ChannelSyncOutbox");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Operation).HasConversion<string>().HasMaxLength(30);
        builder.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(x => x.IdempotencyKey).IsRequired().HasMaxLength(200);
        builder.Property(x => x.AggregateType).HasMaxLength(50);
        builder.Property(x => x.AggregateId).HasMaxLength(100);
        builder.Property(x => x.PayloadJson).HasColumnType("text");
        builder.Property(x => x.LastError).HasMaxLength(2000);

        builder.HasOne(x => x.ChannelConnection)
            .WithMany(x => x.OutboxItems)
            .HasForeignKey(x => x.ChannelConnectionId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(x => new { x.ChannelConnectionId, x.IdempotencyKey }).IsUnique();
        builder.HasIndex(x => new { x.Status, x.AvailableAt });
    }
}

public sealed class ChannelSyncIssueConfiguration : IEntityTypeConfiguration<ChannelSyncIssue>
{
    public void Configure(EntityTypeBuilder<ChannelSyncIssue> builder)
    {
        builder.ToTable("ChannelSyncIssues");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Severity).HasConversion<string>().HasMaxLength(20);
        builder.Property(x => x.IssueType).IsRequired().HasMaxLength(100);
        builder.Property(x => x.ExternalReference).HasMaxLength(200);
        builder.Property(x => x.Message).IsRequired().HasMaxLength(2000);

        builder.HasOne(x => x.ChannelConnection)
            .WithMany(x => x.SyncIssues)
            .HasForeignKey(x => x.ChannelConnectionId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(x => new { x.ChannelConnectionId, x.IsResolved, x.Severity });
    }
}
