using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Services;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;

namespace IVA.HotelManagement.Infrastructure.Data;

public class ApplicationDbContext : IdentityDbContext<ApplicationUser>
{
    private readonly ITenantContext? tenantContext;
    public Guid CurrentTenantId => tenantContext?.IsResolved == true ? tenantContext.Tenant.Id : Guid.Empty;

    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options, ITenantContext? tenantContext = null)
        : base(options)
    {
        this.tenantContext = tenantContext;
    }

    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<TenantSubscription> TenantSubscriptions => Set<TenantSubscription>();
    public DbSet<TenantSubscriptionChange> TenantSubscriptionChanges => Set<TenantSubscriptionChange>();
    public DbSet<PlatformCollection> PlatformCollections => Set<PlatformCollection>();
    public DbSet<PlatformLead> PlatformLeads => Set<PlatformLead>();
    public DbSet<ReleaseCandidate> ReleaseCandidates => Set<ReleaseCandidate>();
    public DbSet<TenantDeletionRecord> TenantDeletionRecords => Set<TenantDeletionRecord>();
    public DbSet<TenantDomain> TenantDomains => Set<TenantDomain>();
    public DbSet<TenantMembership> TenantMemberships => Set<TenantMembership>();
    public DbSet<TenantIntegrationCredential> TenantIntegrationCredentials => Set<TenantIntegrationCredential>();
    public DbSet<PaymentCredentialAudit> PaymentCredentialAudits => Set<PaymentCredentialAudit>();
    public DbSet<Room> Rooms => Set<Room>();
    public DbSet<RoomType> RoomTypes => Set<RoomType>();
    public DbSet<RoomTypeTranslation> RoomTypeTranslations => Set<RoomTypeTranslation>();
    public DbSet<Page> Pages => Set<Page>();
    public DbSet<PageTranslation> PageTranslations => Set<PageTranslation>();
    public DbSet<PageImage> PageImages => Set<PageImage>();
    public DbSet<ContactMessage> ContactMessages => Set<ContactMessage>();
    public DbSet<GuestProfile> GuestProfiles => Set<GuestProfile>();
    public DbSet<ReservationGuest> ReservationGuests => Set<ReservationGuest>();
    public DbSet<KbsNotificationLog> KbsNotificationLogs => Set<KbsNotificationLog>();
    public DbSet<LookupItem> LookupItems => Set<LookupItem>();
    public DbSet<CancellationPolicy> CancellationPolicies => Set<CancellationPolicy>();
    public DbSet<CancellationPolicyTranslation> CancellationPolicyTranslations => Set<CancellationPolicyTranslation>();
    public DbSet<RatePlan> RatePlans => Set<RatePlan>();
    public DbSet<RatePlanTranslation> RatePlanTranslations => Set<RatePlanTranslation>();
    public DbSet<StayRestriction> StayRestrictions => Set<StayRestriction>();
    public DbSet<StayDayClosure> StayDayClosures => Set<StayDayClosure>();
    public DbSet<Reservation> Reservations => Set<Reservation>();
    public DbSet<ReservationChange> ReservationChanges => Set<ReservationChange>();
    public DbSet<Expense> Expenses => Set<Expense>();
    public DbSet<ExpenseCategory> ExpenseCategories => Set<ExpenseCategory>();
    public DbSet<RoomPricing> RoomPricings => Set<RoomPricing>();
    public DbSet<RoomImage> RoomImages => Set<RoomImage>();
    public DbSet<SiteSetting> SiteSettings => Set<SiteSetting>();

    public DbSet<Language> Languages { get; set; }
    public DbSet<Translation> Translations { get; set; }
    public DbSet<RoomTranslation> RoomTranslations { get; set; }
    public DbSet<BlockedDate> BlockedDates { get; set; }
    public DbSet<ICalSyncIssue> ICalSyncIssues => Set<ICalSyncIssue>();
    public DbSet<RoomFeature> RoomFeatures { get; set; }

    // === Ortak Havuz (Katalog) ===
    public DbSet<Feature> Features { get; set; }
    public DbSet<FeatureTranslation> FeatureTranslations { get; set; }

    // === Ek Hizmetler ===
    public DbSet<ExtraService> ExtraServices { get; set; }
    public DbSet<ExtraServiceTranslation> ExtraServiceTranslations { get; set; }
    public DbSet<RoomExtraService> RoomExtraServices { get; set; }
    public DbSet<ReservationExtraService> ReservationExtraServices { get; set; }

    public DbSet<Permission> Permissions { get; set; }
    public DbSet<RolePermission> RolePermissions { get; set; }

    public DbSet<Agency> Agencies { get; set; }
    public DbSet<AgencyRoomPrice> AgencyRoomPrices { get; set; }

    public DbSet<AgencyUser> AgencyUsers { get; set; }

    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<PaymentRefund> PaymentRefunds => Set<PaymentRefund>();
    public DbSet<PaymentEntry> PaymentEntries => Set<PaymentEntry>();
    public DbSet<AppLog> AppLogs => Set<AppLog>();
    public DbSet<ChannelConnection> ChannelConnections => Set<ChannelConnection>();
    public DbSet<ChannexSyncState> ChannexSyncStates => Set<ChannexSyncState>();
    public DbSet<ChannelPropertyMapping> ChannelPropertyMappings => Set<ChannelPropertyMapping>();
    public DbSet<ChannelRoomMapping> ChannelRoomMappings => Set<ChannelRoomMapping>();
    public DbSet<ChannelRatePlanMapping> ChannelRatePlanMappings => Set<ChannelRatePlanMapping>();
    public DbSet<ChannelRoomType> ChannelRoomTypes => Set<ChannelRoomType>();
    public DbSet<ChannelStayRestriction> ChannelStayRestrictions => Set<ChannelStayRestriction>();
    public DbSet<ChannelRoomTypeMember> ChannelRoomTypeMembers => Set<ChannelRoomTypeMember>();
    public DbSet<ChannelRoomTypeRatePlan> ChannelRoomTypeRatePlans => Set<ChannelRoomTypeRatePlan>();
    public DbSet<ChannelBookingRevision> ChannelBookingRevisions => Set<ChannelBookingRevision>();
    public DbSet<ChannelSyncOutbox> ChannelSyncOutbox => Set<ChannelSyncOutbox>();
    public DbSet<ChannelSyncIssue> ChannelSyncIssues => Set<ChannelSyncIssue>();
    public DbSet<NotificationOutbox> NotificationOutbox => Set<NotificationOutbox>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ICalSyncIssue>(entity =>
        {
            entity.Property(e => e.Source).HasMaxLength(30).IsRequired();
            entity.Property(e => e.ExternalId).HasMaxLength(500).IsRequired();
            entity.Property(e => e.Message).HasMaxLength(1000).IsRequired();
            entity.HasIndex(e => new { e.TenantId, e.RoomId, e.Source, e.ExternalId }).IsUnique();
        });
        // === Language ===
        modelBuilder.Entity<Language>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Code).IsRequired().HasMaxLength(10);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(50);
            entity.Property(e => e.NativeName).IsRequired().HasMaxLength(50);
            entity.Property(e => e.FlagIcon).HasMaxLength(20);
            entity.HasIndex(e => e.Code).IsUnique();
        });

        // === Translation ===
        modelBuilder.Entity<Translation>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Key).IsRequired().HasMaxLength(200);
            entity.Property(e => e.Value).IsRequired();
            entity.Property(e => e.Section).IsRequired().HasMaxLength(50);

            entity.HasOne(e => e.Language)
                  .WithMany(l => l.Translations)
                  .HasForeignKey(e => e.LanguageId)
                  .OnDelete(DeleteBehavior.Cascade);

            // Her dil için her key benzersiz olmalı
            entity.HasIndex(e => new { e.LanguageId, e.Key }).IsUnique();

            // Section bazlı sorgular için
            entity.HasIndex(e => e.Section);
            entity.HasIndex(e => e.Key);
        });

        // === RoomTranslation ===
        modelBuilder.Entity<RoomType>(entity =>
        {
            entity.HasIndex(t => new { t.TenantId, t.Name }).IsUnique();
            entity.HasMany(t => t.Rooms).WithOne(r => r.RoomType)
                .HasForeignKey(r => r.RoomTypeId).OnDelete(DeleteBehavior.SetNull);
        });
        modelBuilder.Entity<RoomTypeTranslation>(entity =>
        {
            entity.HasIndex(t => new { t.TenantId, t.RoomTypeId, t.LanguageId }).IsUnique();
            entity.HasOne(t => t.RoomType).WithMany(r => r.Translations)
                .HasForeignKey(t => t.RoomTypeId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(t => t.Language).WithMany()
                .HasForeignKey(t => t.LanguageId).OnDelete(DeleteBehavior.Cascade);
        });
        // === CMS sayfaları (slug kök adres; benzersizlik tenant içinde) ===
        modelBuilder.Entity<Page>(entity =>
        {
            entity.HasIndex(p => new { p.TenantId, p.Slug }).IsUnique();
            entity.HasIndex(p => new { p.TenantId, p.IsPublished, p.SortOrder });
            entity.HasIndex(p => new { p.TenantId, p.LegalDocument }).IsUnique()
                .HasFilter("\"LegalDocument\" IS NOT NULL");
        });
        modelBuilder.Entity<PageTranslation>(entity =>
        {
            entity.HasIndex(t => new { t.TenantId, t.PageId, t.LanguageId }).IsUnique();
            entity.HasOne(t => t.Page).WithMany(p => p.Translations)
                .HasForeignKey(t => t.PageId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(t => t.Language).WithMany()
                .HasForeignKey(t => t.LanguageId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<PageImage>(entity =>
        {
            entity.HasIndex(i => new { i.TenantId, i.PageId, i.DisplayOrder });
            entity.HasOne(i => i.Page).WithMany(p => p.Images)
                .HasForeignKey(i => i.PageId).OnDelete(DeleteBehavior.Cascade);
        });
        // === KBS konaklayanları ve bildirim günlüğü (Heritage). Belge parmak izi rezervasyon içinde tekil. ===
        modelBuilder.Entity<ReservationGuest>(entity =>
        {
            entity.ToTable("ReservationGuests");
            entity.Property(g => g.DocumentNumberEncrypted).IsRequired();
            entity.Property(g => g.DocumentType).HasConversion<int>();
            entity.Property(g => g.KbsStatus).HasConversion<int>();
            entity.HasOne(g => g.Reservation).WithMany(r => r.Guests)
                .HasForeignKey(g => g.ReservationId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(g => new { g.ReservationId, g.DocumentFingerprint }).IsUnique();
        });
        modelBuilder.Entity<KbsNotificationLog>(entity =>
        {
            entity.ToTable("KbsNotificationLogs");
            entity.HasOne(l => l.ReservationGuest).WithMany(g => g.KbsLogs)
                .HasForeignKey(l => l.ReservationGuestId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(l => new { l.ReservationGuestId, l.CreatedAt });
        });
        // === Misafir notu ve kara liste (Heritage; GuestKey başına tek satır, otel içinde tekil — TenantDataModel TenantId ekler) ===
        modelBuilder.Entity<GuestProfile>(entity =>
        {
            entity.ToTable("GuestProfiles");
            entity.HasIndex(e => e.Key).IsUnique();
        });
        // === Tanım listeleri (Heritage: rezervasyon kaynağı / ödeme yöntemi; kod otel içinde tekil — TenantDataModel TenantId ekler) ===
        modelBuilder.Entity<LookupItem>(entity =>
        {
            entity.ToTable("LookupItems");
            entity.Property(x => x.Kind).HasConversion<int>();
            entity.Property(x => x.Code).IsRequired().HasMaxLength(LookupCodes.CodeMaxLength);
            entity.Property(x => x.NameTr).IsRequired().HasMaxLength(LookupCodes.NameMaxLength);
            entity.HasIndex(x => new { x.Kind, x.Code }).IsUnique();
        });
        // === İletişim formu mesajları (panel listesi okunmamış önce, en yeni üstte) ===
        modelBuilder.Entity<ContactMessage>(entity =>
        {
            entity.HasIndex(m => new { m.TenantId, m.IsRead, m.CreatedAt });
        });
        // === İptal / ön ödeme sezonları (Heritage; giriş tarihine göre eşleşir, küçük sıra kazanır) ===
        modelBuilder.Entity<CancellationPolicy>(entity =>
        {
            entity.HasIndex(p => new { p.TenantId, p.IsActive, p.StartDate });
        });
        modelBuilder.Entity<CancellationPolicyTranslation>(entity =>
        {
            entity.HasIndex(t => new { t.TenantId, t.CancellationPolicyId, t.LanguageId }).IsUnique();
            entity.HasOne(t => t.CancellationPolicy).WithMany(p => p.Translations)
                .HasForeignKey(t => t.CancellationPolicyId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(t => t.Language).WithMany()
                .HasForeignKey(t => t.LanguageId).OnDelete(DeleteBehavior.Cascade);
        });
        // Heritage fiyat planları (Standart fiyattan yüzde; tutar kolonu yok).
        modelBuilder.Entity<RatePlan>(entity =>
        {
            entity.Property(p => p.AdjustmentPercent).HasColumnType("decimal(5,2)");
            // Eski sürüm (kolonu tanımaz) yeni şemada plan eklerse varsayılan false: plan OTA'da satılmaz.
            entity.Property(p => p.SellOnChannels).HasDefaultValue(false);
            entity.HasIndex(p => new { p.TenantId, p.IsActive, p.SortOrder });
        });
        modelBuilder.Entity<RatePlanTranslation>(entity =>
        {
            entity.HasIndex(t => new { t.TenantId, t.RatePlanId, t.LanguageId }).IsUnique();
            entity.HasOne(t => t.RatePlan).WithMany(p => p.Translations)
                .HasForeignKey(t => t.RatePlanId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(t => t.Language).WithMany()
                .HasForeignKey(t => t.LanguageId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<RoomTranslation>(entity =>
        {
            entity.HasIndex(rt => new { rt.RoomId, rt.LanguageId }).IsUnique();

            entity.HasOne(rt => rt.Room)
                  .WithMany(r => r.Translations)
                  .HasForeignKey(rt => rt.RoomId)
                  .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(rt => rt.Language)
                  .WithMany()
                  .HasForeignKey(rt => rt.LanguageId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        base.OnModelCreating(modelBuilder); // Identity tablolarını oluşturur

        // === Payment ===
        modelBuilder.Entity<Payment>(entity =>
        {
            entity.HasKey(p => p.Id);
            entity.Property(p => p.ExchangeRateToTry).HasPrecision(18, 8).HasDefaultValue(1m);

            entity.HasOne(p => p.Reservation)
                  .WithMany(r => r.Payments)
                  .HasForeignKey(p => p.ReservationId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        // === AppLog (Serilog tarafından otomatik oluşturulan tablo) ===
        // EF migration'ları bu tabloyu yönetmez; sadece sorgu/silme için map edilir.
        modelBuilder.Entity<AppLog>(entity =>
        {
            entity.ToTable("AppLogs", t => t.ExcludeFromMigrations());
            entity.HasKey(e => e.Id);
        });

        // === RoomFeature ===
        modelBuilder.Entity<RoomFeature>(entity =>
        {
            entity.HasKey(e => e.Id);

            entity.HasOne(e => e.Room)
                  .WithMany(r => r.Features)
                  .HasForeignKey(e => e.RoomId)
                  .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Feature)
                  .WithMany(f => f.RoomFeatures)
                  .HasForeignKey(e => e.FeatureId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        // === Feature (Ortak Havuz / Katalog) ===
        modelBuilder.Entity<Feature>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.IconClass).IsRequired().HasMaxLength(100);
            entity.Property(e => e.Kind).HasConversion<int>();
        });

        // === FeatureTranslation (havuz çevirileri — bir kez tanımlanır) ===
        modelBuilder.Entity<FeatureTranslation>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.LanguageCode).IsRequired().HasMaxLength(5);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(200);

            entity.HasOne(e => e.Feature)
                  .WithMany(f => f.Translations)
                  .HasForeignKey(e => e.FeatureId)
                  .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(e => new { e.FeatureId, e.LanguageCode }).IsUnique();
        });

        // === ExtraService ===
        modelBuilder.Entity<ExtraService>(entity =>
        {
            entity.HasKey(e => e.Id);

            // Fallback / varsayılan alanlar
            entity.Property(e => e.Name)
                  .IsRequired()
                  .HasMaxLength(100);

            entity.Property(e => e.Description)
                  .HasMaxLength(500);

            entity.Property(e => e.IconClass)
                  .HasMaxLength(100);

            entity.Property(e => e.PricingType)
                  .HasConversion<int>();
        });

        // === ExtraServiceTranslation ===
        // Ek hizmet çevirileri burada tutulur.
        // Örnek:
        // ExtraServiceId = 1, LanguageCode = "tr", Name = "Kahvaltı"
        // ExtraServiceId = 1, LanguageCode = "en", Name = "Breakfast"
        // ExtraServiceId = 1, LanguageCode = "ar", Name = "الإفطار"
        modelBuilder.Entity<ExtraServiceTranslation>(entity =>
        {
            entity.HasKey(e => e.Id);

            entity.Property(e => e.LanguageCode)
                  .IsRequired()
                  .HasMaxLength(5);

            entity.Property(e => e.Name)
                  .IsRequired()
                  .HasMaxLength(200);

            entity.Property(e => e.Description)
                  .HasMaxLength(500);

            entity.HasOne(e => e.ExtraService)
                  .WithMany(e => e.Translations)
                  .HasForeignKey(e => e.ExtraServiceId)
                  .OnDelete(DeleteBehavior.Cascade);

            // Bir hizmet için aynı dilde tek çeviri olsun.
            entity.HasIndex(e => new { e.ExtraServiceId, e.LanguageCode })
                  .IsUnique();
        });

        // === RoomExtraService ===
        modelBuilder.Entity<RoomExtraService>(entity =>
        {
            entity.HasKey(e => e.Id);

            entity.HasOne(e => e.Room)
                  .WithMany()
                  .HasForeignKey(e => e.RoomId)
                  .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.ExtraService)
                  .WithMany(e => e.RoomExtraServices)
                  .HasForeignKey(e => e.ExtraServiceId)
                  .OnDelete(DeleteBehavior.Cascade);

            entity.Property(e => e.Price)
                  .HasColumnType("decimal(18,2)");
        });

        // === ReservationExtraService ===
        modelBuilder.Entity<ReservationExtraService>(entity =>
        {
            entity.HasKey(e => e.Id);

            entity.HasOne(e => e.Reservation)
                  .WithMany(e => e.ExtraServices)
                  .HasForeignKey(e => e.ReservationId)
                  .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.ExtraService)
                  .WithMany()
                  .HasForeignKey(e => e.ExtraServiceId)
                  .OnDelete(DeleteBehavior.NoAction);

            entity.Property(e => e.Price)
                  .HasColumnType("decimal(18,2)");

            entity.Property(e => e.TotalAmount)
                  .HasColumnType("decimal(18,2)");

            entity.Property(e => e.ExtraServiceName)
                  .HasMaxLength(100);
        });


        // === Permission ===
        modelBuilder.Entity<Permission>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Key).IsRequired().HasMaxLength(100);
            entity.Property(e => e.DisplayName).IsRequired().HasMaxLength(200);
            entity.Property(e => e.Group).IsRequired().HasMaxLength(100);
            entity.HasIndex(e => e.Key).IsUnique();
        });

        // === RolePermission ===
        modelBuilder.Entity<RolePermission>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.RoleName).IsRequired().HasMaxLength(50);
            entity.Property(e => e.PermissionKey).IsRequired().HasMaxLength(100);
            entity.HasIndex(e => new { e.RoleName, e.PermissionKey }).IsUnique();
        });


        modelBuilder.Entity<Agency>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
        });

        // === AgencyRoomPrice ===
        modelBuilder.Entity<AgencyRoomPrice>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.PricePerNight).HasColumnType("decimal(18,2)");

            entity.HasOne(e => e.Agency)
                  .WithMany(a => a.RoomPrices)
                  .HasForeignKey(e => e.AgencyId)
                  .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Room)
                  .WithMany()
                  .HasForeignKey(e => e.RoomId)
                  .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(e => new { e.AgencyId, e.RoomId }).IsUnique();
        });

        // === Reservation.AgencyId ===
        modelBuilder.Entity<Reservation>(entity =>
        {
            entity.HasOne(r => r.Agency)
                  .WithMany(a => a.Reservations)
                  .HasForeignKey(r => r.AgencyId)
                  .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<AgencyUser>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
            entity.Property(e => e.Phone).IsRequired().HasMaxLength(20);
            entity.Property(e => e.PasswordHash).HasMaxLength(512);
            entity.Property(e => e.SecurityStamp).IsRequired().HasMaxLength(32);
            entity.HasIndex(e => e.Phone).IsUnique();

            entity.HasOne(e => e.Agency)
                  .WithMany(a => a.Users)
                  .HasForeignKey(e => e.AgencyId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        // Konfigürasyonları uygula
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(ApplicationDbContext).Assembly);
        TenantDataModel.Configure(modelBuilder, this);
    }

    // SaveChanges'da otomatik tarih güncelleme
    public override int SaveChanges() => SaveChanges(true);

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        TenantDataModel.ValidateWrites(this);
        ReservationHistoryCapture.Capture(this);
        TenantDataModel.ValidateWrites(this);
        TenantSubscriptionService.ValidateWrites(this);
        PlatformBillingService.ValidateWrites(this);
        if (ChannexChangeCapture.HasChanges(this))
            ChannexChangeCapture.Capture(this, ChannexChangeCapture.Connections(this).ToList());
        UpdateTimestamps();
        AssignGuestAccessTokens();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) => SaveChangesAsync(true, cancellationToken);

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        TenantDataModel.ValidateWrites(this);
        ReservationHistoryCapture.Capture(this);
        TenantDataModel.ValidateWrites(this);
        TenantSubscriptionService.ValidateWrites(this);
        PlatformBillingService.ValidateWrites(this);
        if (ChannexChangeCapture.HasChanges(this))
            ChannexChangeCapture.Capture(this, await ChannexChangeCapture.Connections(this).ToListAsync(cancellationToken));
        UpdateTimestamps();
        AssignGuestAccessTokens();
        return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    // Every new reservation (website, admin, agency, Channex, iCal, import) gets a guest link secret; a group
    // booking sets one shared token explicitly before saving.
    private void AssignGuestAccessTokens()
    {
        foreach (var entry in ChangeTracker.Entries<Reservation>().Where(e => e.State == EntityState.Added))
            entry.Entity.GuestAccessToken ??= GuestAccessTokens.Create();
    }

    private void UpdateTimestamps()
    {
        var now = DateTime.UtcNow;
        var entries = ChangeTracker.Entries()
            .Where(e => e.Entity is BaseEntity &&
                        (e.State == EntityState.Added || e.State == EntityState.Modified));

        foreach (var entry in entries)
        {
            var entity = (BaseEntity)entry.Entity;

            if (entry.State == EntityState.Added)
            {
                entity.CreatedAt = now;
            }

            entity.UpdatedAt = now;
        }
    }
}
