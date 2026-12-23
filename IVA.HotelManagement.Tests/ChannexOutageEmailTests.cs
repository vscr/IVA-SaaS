using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Channex kesintisi: otelin kendi yöneticilerine, otelin kendi SMTP'siyle e-posta. İlk e-posta kesinti Error
// aşamasına geçtiği an, hatırlatma en fazla 24 saatte bir, düzelme e-postası yalnız kesinti e-postası gerçekten
// gittiyse. Zaman, kayıtlı zaman damgaları geriye çekilerek kontrol edilir (yeniden başlatmada da aynı sınır).
public sealed class ChannexOutageEmailTests
{
    private static readonly Guid HotelA = Guid.Parse("aaaaaaaa-0000-4000-8000-00000000000a");
    private static readonly Guid HotelB = Guid.Parse("bbbbbbbb-0000-4000-8000-00000000000b");
    private const string PropertyA = "11111111-1111-4111-8111-111111111111";
    private const string PropertyB = "22222222-2222-4222-8222-222222222222";
    private const string RawHttpError = "Channex HTTP 422 (validation_error: title: has already been taken). API erişimini ve gönderilen alanları kontrol edin.";

    // ---------- 1. İlk e-posta Error aşamasında, 24 saat sınırı, düzelme ----------
    [Fact]
    public async Task FirstMailAtErrorStageReminderOnlyAfter24HoursAndRecoveryOnce()
    {
        var (root, world, clock) = Build();
        await using var _ = root;
        var connection = await SeedHotelAsync(root, world, HotelA, "Otel A", "hotel-a", PropertyA, DateTime.UtcNow.AddMinutes(-29));
        var log = new CycleLog();

        // 29 dakika: kesinti henüz yok, e-posta yok.
        await FailAsync(root, HotelA, connection, log);
        Assert.Empty(log.Errors);
        Assert.Empty(await RowsAsync(root, HotelA));

        // 31 dakika: ilk Error logu ile aynı anda tek kesinti e-postası.
        var since = DateTime.UtcNow.AddMinutes(-31);
        await SetLastSuccessAsync(root, HotelA, connection, since);
        await FailAsync(root, HotelA, connection, log);
        Assert.Single(log.Errors);
        var first = Assert.Single(await RowsAsync(root, HotelA));
        Assert.Equal(NotificationOutboxKind.ChannexOutage, first.Kind);
        Assert.Equal(1, await DeliverAsync(root, HotelA));
        Assert.Equal(["admin@hotel-a.test", "owner@hotel-a.test"], world.Sent.Select(m => m.To).Order());
        Assert.All(world.Sent, m => Assert.Equal("Channex bağlantısı kesildi – Otel A", m.Subject));
        Assert.Contains(Turkey(since), world.Sent[0].Body);

        // Aynı dakika ve saatlik log hatırlatmaları: log tekrar yazılır, e-posta yazılmaz.
        await FailAsync(root, HotelA, connection, log);
        Assert.Single(log.Errors);
        await HourPassesAsync(root, HotelA, clock);
        await FailAsync(root, HotelA, connection, log);
        Assert.Equal(2, log.Errors.Count);
        await AgeMailsAsync(root, HotelA, TimeSpan.FromHours(23));
        await HourPassesAsync(root, HotelA, clock);
        await FailAsync(root, HotelA, connection, log);
        Assert.Equal(3, log.Errors.Count);
        Assert.Single(await RowsAsync(root, HotelA));
        Assert.Equal(0, await DeliverAsync(root, HotelA));
        Assert.Equal(2, world.Sent.Count);

        // 24 saat doldu: tek hatırlatma; hemen ardından yeni saatlik log ikinci bir hatırlatma üretmez.
        await AgeMailsAsync(root, HotelA, TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1));
        await HourPassesAsync(root, HotelA, clock);
        await FailAsync(root, HotelA, connection, log);
        Assert.Equal(2, (await RowsAsync(root, HotelA)).Count);
        await HourPassesAsync(root, HotelA, clock);
        await FailAsync(root, HotelA, connection, log);
        Assert.Equal(5, log.Errors.Count);
        Assert.Equal(2, (await RowsAsync(root, HotelA)).Count);
        Assert.Equal(1, await DeliverAsync(root, HotelA));
        Assert.Equal(4, world.Sent.Count);
        Assert.All(world.Sent.Skip(2), m => Assert.Equal("Channex bağlantısı hâlâ kesik – Otel A", m.Subject));

        // Düzelme: bir kez "yeniden çalışıyor"; sonraki başarılı turlar yeni e-posta üretmez.
        await SucceedAsync(root, HotelA, connection, log);
        await SucceedAsync(root, HotelA, connection, log);
        Assert.Equal(1, await DeliverAsync(root, HotelA));
        Assert.Equal(6, world.Sent.Count);
        Assert.All(world.Sent.Skip(4), m => Assert.Equal("Channex bağlantısı yeniden çalışıyor – Otel A", m.Subject));
        Assert.Contains(Turkey(since), world.Sent[^1].Body);
        Assert.Equal(3, (await RowsAsync(root, HotelA)).Count);
        Assert.All(await RowsAsync(root, HotelA), r => Assert.Equal((NotificationOutboxStatus.Completed, null), (r.Status, r.LastError)));
    }

    // ---------- 2. Düzelme e-postası yalnız kesinti e-postası gittiyse ----------
    [Fact]
    public async Task ShortOutageThatNeverReachedErrorSendsNothingOnRecovery()
    {
        var (root, world, _) = Build();
        await using var __ = root;
        var connection = await SeedHotelAsync(root, world, HotelA, "Otel A", "hotel-a", PropertyA, DateTime.UtcNow.AddMinutes(-29));
        var log = new CycleLog();
        await FailAsync(root, HotelA, connection, log);
        await SucceedAsync(root, HotelA, connection, log);

        Assert.Empty(await RowsAsync(root, HotelA));
        Assert.Equal(0, await DeliverAsync(root, HotelA));
        Assert.Empty(world.Sent);
    }

    [Fact]
    public async Task RecoveryIsSilentWhenTheOutageMailWasSkippedEvenIfSmtpIsEnabledLater()
    {
        var (root, world, _) = Build();
        await using var __ = root;
        var connection = await SeedHotelAsync(root, world, HotelA, "Otel A", "hotel-a", PropertyA, DateTime.UtcNow.AddHours(-2));
        var log = new CycleLog();
        world.Smtp[HotelA].IsEnabled = false;
        await FailAsync(root, HotelA, connection, log);
        Assert.Equal(1, await DeliverAsync(root, HotelA));
        Assert.Equal(NotificationOutboxProcessor.NotSent, Assert.Single(await RowsAsync(root, HotelA)).LastError);

        world.Smtp[HotelA].IsEnabled = true;
        await SucceedAsync(root, HotelA, connection, log);
        Assert.Equal(1, await DeliverAsync(root, HotelA));
        Assert.Empty(world.Sent);
        Assert.All(await RowsAsync(root, HotelA), r => Assert.Equal((NotificationOutboxStatus.Completed, 1, NotificationOutboxProcessor.NotSent),
            (r.Status, r.AttemptCount, r.LastError)));
    }

    [Fact]
    public async Task OutageThatEndsBeforeItsMailLeavesSendsNeitherMail()
    {
        var (root, world, _) = Build();
        await using var __ = root;
        var connection = await SeedHotelAsync(root, world, HotelA, "Otel A", "hotel-a", PropertyA, DateTime.UtcNow.AddHours(-2));
        var log = new CycleLog();
        await FailAsync(root, HotelA, connection, log);
        await SucceedAsync(root, HotelA, connection, log);

        Assert.Equal(2, await DeliverAsync(root, HotelA));
        Assert.Empty(world.Sent);
    }

    // ---------- 3. SMTP yok / yönetici adresi yok / modül kapalı / bağlantı kaldırıldı ----------
    [Theory]
    [InlineData("smtp_disabled")]
    [InlineData("smtp_without_host")]
    [InlineData("no_admin_emails")]
    [InlineData("module_disabled")]
    [InlineData("platform_disabled")]
    [InlineData("connection_removed")]
    [InlineData("connection_replaced")]
    public async Task NothingIsSentAndNothingRetriesWhenTheHotelCannotOrMustNotBeMailed(string condition)
    {
        var (root, world, _) = Build();
        await using var __ = root;
        var connection = await SeedHotelAsync(root, world, HotelA, "Otel A", "hotel-a", PropertyA, DateTime.UtcNow.AddHours(-2));
        await FailAsync(root, HotelA, connection, new CycleLog());
        await using (var scope = Hotel(root, HotelA))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            switch (condition)
            {
                case "smtp_disabled": world.Smtp[HotelA].IsEnabled = false; break;
                case "smtp_without_host": world.Smtp[HotelA].Host = ""; break;
                case "no_admin_emails": world.Smtp[HotelA].AdminEmail = " , "; break;
                case "module_disabled": world.Site[HotelA]["module_channel_channex_enabled"] = "false"; break;
                case "platform_disabled": (await db.Tenants.SingleAsync(t => t.Id == HotelA)).ChannexWebhookEnabled = false; break;
                case "connection_removed":
                    db.ChannelConnections.Remove(await db.ChannelConnections.Include(c => c.SyncIssues).Include(c => c.Properties).SingleAsync());
                    break;
                case "connection_replaced": (await db.Tenants.SingleAsync(t => t.Id == HotelA)).ChannexWebhookPropertyId = PropertyB; break;
            }
            await db.SaveChangesAsync();
        }

        Assert.Equal(1, await DeliverAsync(root, HotelA));
        Assert.Empty(world.Sent);
        Assert.Equal(0, world.Attempts);
        var row = Assert.Single(await RowsAsync(root, HotelA));
        Assert.Equal((NotificationOutboxStatus.Completed, 1, NotificationOutboxProcessor.NotSent), (row.Status, row.AttemptCount, row.LastError));
    }

    // ---------- 4. Gönderim hatası Channex turunu bozmaz ----------
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MailFailureNeverBreaksTheCycleAndIsRetriedByTheQueue(bool throws)
    {
        var (root, world, _) = Build();
        await using var __ = root;
        var connection = await SeedHotelAsync(root, world, HotelA, "Otel A", "hotel-a", PropertyA, DateTime.UtcNow.AddHours(-2));
        var log = new CycleLog();
        world.Failing.Add(HotelA);
        world.Throws = throws;

        await FailAsync(root, HotelA, connection, log);
        Assert.Equal(0, await DeliverAsync(root, HotelA));
        var row = Assert.Single(await RowsAsync(root, HotelA));
        Assert.Equal((NotificationOutboxStatus.Pending, 1, "InvalidOperationException"), (row.Status, row.AttemptCount, row.LastError));
        Assert.True(row.AvailableAt > DateTime.UtcNow);

        // The cycle state is exactly the outage state; the mail failure did not touch it.
        await using (var scope = Hotel(root, HotelA))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(ChannexCycleHealth.ApiKeyError, (await db.ChannelConnections.SingleAsync()).LastError);
            var notice = await db.ChannelSyncIssues.SingleAsync();
            Assert.Equal((ChannelSyncIssueSeverity.Error, false), (notice.Severity, notice.IsResolved));
        }

        // Recovery still succeeds while SMTP is down.
        await SucceedAsync(root, HotelA, connection, log);
        await using (var scope = Hotel(root, HotelA))
        {
            var current = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().ChannelConnections.SingleAsync();
            Assert.Null(current.LastError);
            Assert.True(current.LastSuccessfulSyncAt > DateTime.UtcNow.AddMinutes(-1));
        }
    }

    [Fact]
    public async Task FailedEnqueueIsLoggedAndTheCycleCarriesOn()
    {
        var (root, world, clock) = Build();
        await using var __ = root;
        var connection = await SeedHotelAsync(root, world, HotelA, "Otel A", "hotel-a", PropertyA, DateTime.UtcNow.AddHours(-2));
        var log = new CycleLog();
        clock.FailOutboxInsert = true;

        await FailAsync(root, HotelA, connection, log);
        Assert.Single(log.Errors);
        Assert.Contains("Channex kesinti e-postası kuyruğa alınamadı ({FailureType}).", log.Messages);
        Assert.Empty(await RowsAsync(root, HotelA));
        await using (var scope = Hotel(root, HotelA))
            Assert.Equal(ChannelSyncIssueSeverity.Error, (await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().ChannelSyncIssues.SingleAsync()).Severity);

        // The next hourly reminder queues the first mail once the database accepts it again.
        clock.FailOutboxInsert = false;
        await HourPassesAsync(root, HotelA, clock);
        await FailAsync(root, HotelA, connection, log);
        Assert.Equal(1, await DeliverAsync(root, HotelA));
        Assert.Equal(2, world.Sent.Count);
        Assert.All(world.Sent, m => Assert.StartsWith("Channex bağlantısı kesildi", m.Subject));
    }

    // ---------- 5. Otel izolasyonu ----------
    [Fact]
    public async Task OneHotelsOutageNeverUsesAnotherHotelsSmtpOrAdmins()
    {
        var (root, world, _) = Build();
        await using var __ = root;
        var connectionA = await SeedHotelAsync(root, world, HotelA, "Otel A", "hotel-a", PropertyA, DateTime.UtcNow.AddHours(-2));
        var connectionB = await SeedHotelAsync(root, world, HotelB, "Otel B", "hotel-b", PropertyB, DateTime.UtcNow);
        var log = new CycleLog();

        await FailAsync(root, HotelA, connectionA, log);
        await SucceedAsync(root, HotelB, connectionB, log);
        // B's queue worker sees nothing of A's outage.
        Assert.Equal(0, await DeliverAsync(root, HotelB));
        Assert.Empty(world.Sent);
        Assert.Empty(await RowsAsync(root, HotelB));

        Assert.Equal(1, await DeliverAsync(root, HotelA));
        Assert.Equal(2, world.Sent.Count);
        Assert.All(world.Sent, m =>
        {
            Assert.Equal((HotelA, "smtp.hotel-a.test"), (m.Tenant, m.SmtpHost));
            Assert.EndsWith("@hotel-a.test", m.To);
            Assert.Contains("Otel A", m.Body);
            Assert.DoesNotContain("Otel B", m.Body);
        });

        // Both down at once: each hotel's mail goes only through its own SMTP to its own admins.
        await SetLastSuccessAsync(root, HotelB, connectionB, DateTime.UtcNow.AddHours(-1));
        await FailAsync(root, HotelB, connectionB, log, RawHttpError);
        Assert.Equal(1, await DeliverAsync(root, HotelB));
        Assert.Equal(0, await DeliverAsync(root, HotelA));
        var hotelB = world.Sent.Skip(2).ToList();
        Assert.Equal(2, hotelB.Count);
        Assert.All(hotelB, m =>
        {
            Assert.Equal((HotelB, "smtp.hotel-b.test", "Channex bağlantısı kesildi – Otel B"), (m.Tenant, m.SmtpHost, m.Subject));
            Assert.EndsWith("@hotel-b.test", m.To);
        });
        Assert.DoesNotContain(world.Sent, m => m.Tenant == HotelA && m.To.EndsWith("@hotel-b.test", StringComparison.Ordinal));
    }

    // ---------- 6. İçerik: sade Türkçe, teknik ayrıntı yok ----------
    [Theory]
    [InlineData(ChannexCycleHealth.ApiKeyError, "Channex API anahtarı geçersiz veya yetkisi kaldırılmış.", "platform yöneticisiyle (IVA) iletişime geçin")]
    [InlineData("Channex ACK gönderilemedi. " + ChannexCycleHealth.ApiKeyError, "Channex API anahtarı geçersiz veya yetkisi kaldırılmış.", "Yeni anahtarın girilmesi için")]
    [InlineData("Channex zamanında yanıt vermedi (zaman aşımı).", "Channex zamanında yanıt vermiyor.", "her dakika kendiliğinden yeniden deniyor")]
    [InlineData("Channex API bağlantısı kurulamadı.", "Channex'e bağlanılamıyor.", "her dakika kendiliğinden yeniden deniyor")]
    [InlineData(RawHttpError, "Channex ile eşitleme tamamlanamıyor.", "her dakika kendiliğinden yeniden deniyor")]
    public async Task MailIsPlainTurkishWithoutKeysOrRawErrors(string reason, string cause, string action)
    {
        var (root, world, _) = Build();
        await using var __ = root;
        var connection = await SeedHotelAsync(root, world, HotelA, "Otel A", "hotel-a", PropertyA, DateTime.UtcNow.AddHours(-2));
        // Panel bağlantısı otelin platformdaki doğrulanmış adresinden (arka plan işi: istek yok, yine https).
        await SeedDomainAsync(root, HotelA, "otel-a.ivapms.com");
        await SeedHotelAsync(root, world, HotelB, "Otel B", "hotel-b", PropertyB, DateTime.UtcNow);
        await SeedDomainAsync(root, HotelB, "otel-b.ivapms.com");
        await FailAsync(root, HotelA, connection, new CycleLog(), reason);
        Assert.Equal(1, await DeliverAsync(root, HotelA));

        var body = System.Net.WebUtility.HtmlDecode(world.Sent[0].Body);
        Assert.Contains(cause, body);
        Assert.Contains(action, body);
        Assert.Contains("(Türkiye saati)", body);
        Assert.Contains("Otel A", body);
        Assert.Contains("background:#1B2A4A; padding:18px 30px;", body); // the neutral staff mail header
        Assert.Contains("href='https://otel-a.ivapms.com/admin/ChannelManager'", body);
        Assert.DoesNotContain("otel-b", body);
        foreach (var secret in new[] { "HTTP", "validation", "already been taken", PropertyA, "Platformdan yeni anahtar girin", "Exception", "secret-key" })
            Assert.DoesNotContain(secret, body);
    }

    // ================= helpers =================

    private sealed record SentMail(Guid Tenant, string SmtpHost, string To, string Subject, string Body);

    // The "platform": every hotel's own SMTP settings and site settings, and one shared view of what left.
    private sealed class World
    {
        public Dictionary<Guid, SmtpSettings> Smtp { get; } = [];
        public Dictionary<Guid, Dictionary<string, string?>> Site { get; } = [];
        public HashSet<Guid> Failing { get; } = [];
        public bool Throws { get; set; }
        public int Attempts { get; set; }
        public List<SentMail> Sent { get; } = [];
    }

    private sealed class Context : ITenantContext
    {
        public Guid Id { get; set; }
        public bool IsResolved => Id != Guid.Empty;
        public TenantIdentity Tenant => IsResolved ? new(Id, "hotel", "Tenant " + Id.ToString("N")[..4]) : throw new InvalidOperationException();
        public TenantRole? Role => null;
        public string? UserId => null;
    }

    private sealed class HotelMailConfiguration(World world, ITenantContext tenant) : IMailConfigurationService
    {
        public Task<SmtpSettings> GetSettingsAsync() => Task.FromResult(world.Smtp[tenant.Tenant.Id]);
        public Task SaveSettingsAsync(SmtpSettings settings, string? newPassword) => throw new NotSupportedException();
    }

    private sealed class HotelSiteSettings(World world, ITenantContext tenant) : ISiteSettingService
    {
        public Task<string?> GetValueAsync(string key) => Task.FromResult(world.Site[tenant.Tenant.Id].GetValueOrDefault(key));
        public Task<Dictionary<string, string?>> GetAllAsync() => Task.FromResult(new Dictionary<string, string?>(world.Site[tenant.Tenant.Id]));
        public Task SetValueAsync(string key, string? value) => throw new NotSupportedException();
    }

    // Records which hotel's SMTP settings each message would have used.
    private sealed class HotelMail(World world, IMailConfigurationService configuration, ITenantContext tenant) : IEmailService
    {
        public async Task<bool> IsEnabledAsync()
        {
            var settings = await configuration.GetSettingsAsync();
            return settings.IsEnabled && !string.IsNullOrWhiteSpace(settings.Host);
        }

        public async Task<(bool Success, string? Error)> SendEmailAsync(string toEmail, string toName, string subject, string htmlBody)
        {
            world.Attempts++;
            var settings = await configuration.GetSettingsAsync();
            if (world.Failing.Contains(tenant.Tenant.Id))
            {
                if (world.Throws) throw new InvalidOperationException("smtp said: secret-key");
                return (false, "smtp said: secret-key");
            }
            world.Sent.Add(new SentMail(tenant.Tenant.Id, settings.Host, toEmail, subject, htmlBody));
            return (true, null);
        }
    }

    // Persisted timestamps are the clock: SaveChanges stamps UpdatedAt, so a notice is aged after stamping.
    private sealed class Clock : SaveChangesInterceptor
    {
        public DateTime? IssueUpdatedAt { get; set; }
        public bool FailOutboxInsert { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var tracker = eventData.Context!.ChangeTracker;
            if (FailOutboxInsert && tracker.Entries<NotificationOutbox>().Any(e => e.State == EntityState.Added))
                throw new DbUpdateException("outbox unavailable");
            if (IssueUpdatedAt is { } at)
                foreach (var entry in tracker.Entries<ChannelSyncIssue>().Where(e => e.State == EntityState.Modified))
                    entry.Entity.UpdatedAt = at;
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class CycleLog : ILogger
    {
        public List<(LogLevel Level, string Template)> Events { get; } = [];
        public List<string> Errors => Events.Where(e => e.Level == LogLevel.Error).Select(e => e.Template).ToList();
        public List<string> Messages => Events.Select(e => e.Template).ToList();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Events.Add((logLevel, ((IReadOnlyList<KeyValuePair<string, object?>>)state!)[^1].Value!.ToString()!));
    }

    private static (ServiceProvider Root, World World, Clock Clock) Build()
    {
        var world = new World();
        var clock = new Clock();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .AddInterceptors(clock).Options;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(world);
        services.AddScoped<Context>();
        services.AddScoped<ITenantContext>(s => s.GetRequiredService<Context>());
        services.AddScoped(s => new ApplicationDbContext(options, s.GetRequiredService<ITenantContext>()));
        services.AddScoped<IMailConfigurationService, HotelMailConfiguration>();
        services.AddScoped<ISiteSettingService, HotelSiteSettings>();
        services.AddScoped<IModuleService, ModuleService>();
        services.AddScoped<IEmailService, HotelMail>();
        services.AddScoped<NotificationDeliveryContext>();
        services.AddSingleton(NotificationDeliveryTests.Stub.For<IReservationNotificationService>(_ => Task.CompletedTask));
        services.AddScoped<ITenantSiteAddress, IVA.HotelManagement.Infrastructure.Services.Tenancy.TenantSiteAddress>();
        services.AddScoped<IChannexOutageNotifier, ChannexOutageNotifier>();
        services.AddScoped<NotificationOutboxProcessor>();
        return (services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true }), world, clock);
    }

    private static AsyncServiceScope Hotel(ServiceProvider root, Guid tenantId)
    {
        var scope = root.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<Context>().Id = tenantId;
        return scope;
    }

    private static async Task<int> SeedHotelAsync(ServiceProvider root, World world, Guid tenantId, string name, string slug,
        string propertyId, DateTime lastSuccess)
    {
        world.Smtp[tenantId] = new SmtpSettings
        {
            IsEnabled = true, Host = $"smtp.{slug}.test", Port = 587, Username = "user", Password = "secret-key",
            FromEmail = $"noreply@{slug}.test", AdminEmail = $"admin@{slug}.test, owner@{slug}.test,ADMIN@{slug}.test"
        };
        var site = world.Site.GetValueOrDefault(tenantId) ?? [];
        site["site_name"] = name;
        site["module_channel_channex_enabled"] = "true";
        world.Site[tenantId] = site;
        await using var scope = Hotel(root, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        db.Tenants.Add(new Tenant
        {
            Id = tenantId, Slug = slug, Name = name + " tenant", IsActive = true, AllowedModulesJson = "[\"channel_channex\"]",
            ChannexWebhookEnabled = true, ChannexWebhookPropertyId = propertyId
        });
        var connection = new ChannelConnection
        {
            ProviderCode = ChannexStagingMappingService.ProviderCode, DisplayName = "Channex", ApiBaseUrl = ChannexStagingClient.BaseUrl,
            LastSuccessfulSyncAt = lastSuccess, Properties = [new ChannelPropertyMapping { ExternalPropertyId = propertyId, PropertyName = name }]
        };
        db.ChannelConnections.Add(connection);
        await db.SaveChangesAsync();
        return connection.Id;
    }

    private static async Task SeedDomainAsync(ServiceProvider root, Guid tenantId, string host)
    {
        await using var scope = Hotel(root, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        db.TenantDomains.Add(new TenantDomain { TenantId = tenantId, Host = host, IsPrimary = true, VerifiedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
    }

    private static async Task FailAsync(ServiceProvider root, Guid tenantId, int connectionId, CycleLog log,
        string reason = ChannexCycleHealth.ApiKeyError)
    {
        await using var scope = Hotel(root, tenantId);
        await ChannexCycleHealth.RecordFailureAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), connectionId, reason, log, default);
    }

    private static async Task SucceedAsync(ServiceProvider root, Guid tenantId, int connectionId, CycleLog log)
    {
        await using var scope = Hotel(root, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await ChannexCycleHealth.RecordSuccessAsync(db, await db.ChannelConnections.SingleAsync(c => c.Id == connectionId), log, default);
    }

    private static async Task<int> DeliverAsync(ServiceProvider root, Guid tenantId)
    {
        await using var scope = Hotel(root, tenantId);
        return await scope.ServiceProvider.GetRequiredService<NotificationOutboxProcessor>().ProcessDueAsync(default);
    }

    private static async Task<List<NotificationOutbox>> RowsAsync(ServiceProvider root, Guid tenantId)
    {
        await using var scope = Hotel(root, tenantId);
        return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().NotificationOutbox.AsNoTracking()
            .OrderBy(r => r.Id).ToListAsync();
    }

    private static async Task SetLastSuccessAsync(ServiceProvider root, Guid tenantId, int connectionId, DateTime value)
    {
        await using var scope = Hotel(root, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        (await db.ChannelConnections.SingleAsync(c => c.Id == connectionId)).LastSuccessfulSyncAt = value;
        await db.SaveChangesAsync();
    }

    // The persisted hourly log window has passed.
    private static async Task HourPassesAsync(ServiceProvider root, Guid tenantId, Clock clock)
    {
        await using var scope = Hotel(root, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var notice = await db.ChannelSyncIssues.SingleAsync(i => i.IssueType == ChannexCycleHealth.OutageIssueType && !i.IsResolved);
        db.Entry(notice).Property(i => i.UpdatedAt).IsModified = true;
        clock.IssueUpdatedAt = DateTime.UtcNow.AddMinutes(-61);
        try { await db.SaveChangesAsync(); }
        finally { clock.IssueUpdatedAt = null; }
    }

    // Queued mails were created earlier than they were (CreatedAt is only stamped on insert).
    private static async Task AgeMailsAsync(ServiceProvider root, Guid tenantId, TimeSpan age)
    {
        await using var scope = Hotel(root, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        foreach (var row in await db.NotificationOutbox.ToListAsync()) row.CreatedAt -= age;
        await db.SaveChangesAsync();
    }

    private static string Turkey(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc),
        IVA.HotelManagement.Infrastructure.Services.Tenancy.TenantTimeZone.Resolve("Europe/Istanbul")).ToString("dd.MM.yyyy HH:mm");
}
