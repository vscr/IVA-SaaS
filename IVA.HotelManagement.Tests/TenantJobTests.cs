using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantJobTests
{
    private static readonly Guid A = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly Guid B = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
    private static readonly Guid Inactive = Guid.Parse("cccccccc-cccc-4ccc-8ccc-cccccccccccc");

    [Fact]
    public async Task DispatcherIsolatesScopesSkipsInactiveAndContinuesAfterFailure()
    {
        await using var host = await Host();
        var visited = new List<Guid>();
        var probes = new List<ScopedProbe>();
        var dispatcher = host.GetRequiredService<TenantJobDispatcher>();
        await dispatcher.RunAsync("test", async (services, ct) =>
        {
            var probe = services.GetRequiredService<ScopedProbe>();
            probes.Add(probe);
            visited.Add(probe.Id);
            var db = services.GetRequiredService<ApplicationDbContext>();
            db.SiteSettings.Add(new SiteSetting { Key = "job", Value = probe.Id.ToString() });
            await db.SaveChangesAsync(ct);
            if (probe.Id == A) throw new InvalidOperationException("one tenant failed");
        }, default);
        Assert.Equal(new[] { A, B }, visited);
        Assert.All(probes, p => Assert.True(p.Disposed));
        Assert.NotSame(probes[0], probes[1]);
        await dispatcher.RunAsync("read", async (services, ct) =>
        {
            var db = services.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(db.CurrentTenantId.ToString(), (await db.SiteSettings.SingleAsync(ct)).Value);
        }, default);
    }

    [Fact]
    public async Task DispatcherRechecksActiveStatusAndPropagatesCancellation()
    {
        await using var host = await Host();
        var visited = new List<Guid>();
        await host.GetRequiredService<TenantJobDispatcher>().RunAsync("deactivate", async (sp, ct) =>
        {
            visited.Add(sp.GetRequiredService<ITenantContext>().Tenant.Id);
            var db = sp.GetRequiredService<ApplicationDbContext>();
            (await db.Tenants.SingleAsync(t => t.Id == B, ct)).IsActive = false;
            await db.SaveChangesAsync(ct);
        }, default);
        Assert.Equal(new[] { A }, visited);
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.GetRequiredService<TenantJobDispatcher>().RunAsync("cancel", (_, ct) =>
        {
            cancellation.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }, cancellation.Token));
    }

    [Fact]
    public async Task CompatibilityDispatcherOnlyRunsTheExplicitLegacyHotel()
    {
        await using var host = await Host(false);
        var count = 0;
        await host.GetRequiredService<TenantJobDispatcher>().RunAsync("legacy", (sp, _) =>
        {
            count++;
            Assert.Equal(SingleTenantCompatibility.TenantId, sp.GetRequiredService<ScopedProbe>().Id);
            return Task.CompletedTask;
        }, default);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task ExpiryUsesEachHotelsTimeoutAndInvalidatesOnlyChangedInventory()
    {
        await using var host = await Host();
        foreach (var id in new[] { A, B })
        {
            await using var scope = host.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var room = new Room { Name = "Room", RoomCode = "101" };
            db.Rooms.Add(room);
            db.Reservations.Add(new Reservation { Room = room, GuestName = "Test", CheckInDate = new DateTime(2026, 10, 1), CheckOutDate = new DateTime(2026, 10, 2),
                CreatedAt = DateTime.UtcNow.AddHours(-1), PaymentMethod = PaymentMethods.CreditCard, Status = ReservationStatus.Pending });
            db.SiteSettings.Add(new SiteSetting { Key = "reservation_timeout_creditcard_minutes", Value = id == A ? "30" : "120" });
            await db.SaveChangesAsync();
            scope.ServiceProvider.GetRequiredService<TenantMemoryCache>().Set("availability_overview_2026_10", "cached");
        }
        await host.GetRequiredService<TenantJobDispatcher>().RunAsync("expiry", (sp, ct) => sp.GetRequiredService<ReservationExpiryJob>().RunAsync(ct), default);
        await host.GetRequiredService<TenantJobDispatcher>().RunAsync("verify", async (sp, ct) =>
        {
            var id = sp.GetRequiredService<ITenantContext>().Tenant.Id;
            var row = await sp.GetRequiredService<ApplicationDbContext>().Reservations.SingleAsync(ct);
            Assert.Equal(id == A ? ReservationStatus.Cancelled : ReservationStatus.Pending, row.Status);
            Assert.Equal(id == B, sp.GetRequiredService<TenantMemoryCache>().TryGetValue("availability_overview_2026_10", out _));
        }, default);
    }

    // Acente A-0 (16.11.2026): acente talebi "Nakit" kaydedilir; havale süresine (varsayılan 2 saat) düşüp otel onaylamadan
    // iptal olmamalı. Aynı yaştaki havale bekleyen web rezervasyonu ve acentesiz Nakit kaydı bugünkü gibi iptal olur.
    [Fact]
    public async Task ExpiryKeepsAgencyRequestWithinApprovalWindowButCancelsUnpaidWebReservations()
    {
        await using var host = await Host();
        await using (var scope = host.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(A);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var room = new Room { Name = "Room", RoomCode = "101" };
            var agency = new Agency { Name = "Acente", IsActive = true };
            db.Rooms.Add(room);
            db.Agencies.Add(agency);
            var old = DateTime.UtcNow.AddHours(-3); // havale varsayılanı 2 saat
            db.Reservations.AddRange(
                new Reservation { Room = room, Agency = agency, GuestName = "agency", Source = ReservationSources.Agency, PaymentMethod = PaymentMethods.Cash,
                    Status = ReservationStatus.Pending, CheckInDate = new DateTime(2026, 12, 1), CheckOutDate = new DateTime(2026, 12, 3), CreatedAt = old },
                new Reservation { Room = room, GuestName = "web", Source = ReservationSources.Direct, PaymentMethod = PaymentMethods.BankTransfer,
                    Status = ReservationStatus.Pending, CheckInDate = new DateTime(2026, 12, 5), CheckOutDate = new DateTime(2026, 12, 6), CreatedAt = old },
                new Reservation { Room = room, GuestName = "cash", PaymentMethod = PaymentMethods.Cash,
                    Status = ReservationStatus.Pending, CheckInDate = new DateTime(2026, 12, 7), CheckOutDate = new DateTime(2026, 12, 8), CreatedAt = old });
            await db.SaveChangesAsync();
            // SaveChanges eklemede CreatedAt'i "şimdi" yapar; talebi 3 saat önce gelmiş gibi yaşlandır.
            foreach (var row in db.Reservations.Local) row.CreatedAt = old;
            await db.SaveChangesAsync();
        }
        await host.GetRequiredService<TenantJobDispatcher>().RunAsync("expiry", (sp, ct) => sp.GetRequiredService<ReservationExpiryJob>().RunAsync(ct), default);
        await using (var scope = host.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(A);
            var rows = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Reservations.AsNoTracking().ToDictionaryAsync(r => r.GuestName, r => r.Status);
            Assert.Equal(ReservationStatus.Pending, rows["agency"]);
            Assert.Equal(ReservationStatus.Cancelled, rows["web"]);
            Assert.Equal(ReservationStatus.Cancelled, rows["cash"]);
        }
    }

    [Fact]
    public async Task ManualIcalUsesRequestScopeRatherThanCreatingUnresolvedScope()
    {
        await using var host = await Host();
        await using var scope = host.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(B);
        var settings = scope.ServiceProvider.GetRequiredService<ISiteSettingService>();
        await new TenantCatalogService(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>()).SetModulesAsync(B, null, ["ical_sync"]);
        await settings.SetValueAsync("ical_sync_enabled", "true");
        // Empty tenant: succeeds without external calls; a fresh unresolved scope would
        // see no settings and reject the request instead.
        await scope.ServiceProvider.GetRequiredService<ICalSyncService>().SyncNowAsync();
        await using var other = host.CreateAsyncScope();
        await other.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(A);
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.ServiceProvider.GetRequiredService<ICalSyncService>().SyncNowAsync());
    }

    [Fact]
    public async Task IcalScheduleIsIndependentPerTenantAndReenableResetsItsDueTime()
    {
        await using var host = await Host();
        await host.GetRequiredService<TenantJobDispatcher>().RunAsync("enable", async (sp, _) =>
        {
            var settings = sp.GetRequiredService<ISiteSettingService>();
            await new TenantCatalogService(sp.GetRequiredService<ApplicationDbContext>()).SetModulesAsync(sp.GetRequiredService<ITenantContext>().Tenant.Id, null, ["ical_sync"]);
            await settings.SetValueAsync("ical_sync_enabled", "true");
            await settings.SetValueAsync("ical_sync_interval_minutes", "60");
        }, default);
        using var worker = new ICalWorker(host.GetRequiredService<TenantJobDispatcher>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ICalWorker>.Instance);
        await worker.RunOnceAsync(default);
        Assert.Equal(new[] { A, B }, host.GetRequiredService<IcalCalls>().Ids);
        await worker.RunOnceAsync(default);
        Assert.Equal(2, host.GetRequiredService<IcalCalls>().Ids.Count);
        await using var scope = host.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(A);
        var settingsA = scope.ServiceProvider.GetRequiredService<ISiteSettingService>();
        await settingsA.SetValueAsync("ical_sync_enabled", "false");
        await worker.RunOnceAsync(default);
        await settingsA.SetValueAsync("ical_sync_enabled", "true");
        await worker.RunOnceAsync(default);
        Assert.Equal(new[] { A, B, A }, host.GetRequiredService<IcalCalls>().Ids);
    }

    [Fact]
    public async Task TenantOptionsNeverInheritGlobalHotelCredentials()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tenancy:EnableMultiTenantHosting"] = "true",
            ["Channex:ApiKey"] = "global-secret",
            ["Iyzico:SecretKey"] = "global-payment",
            ["SmtpSettings:Password"] = "global-smtp",
            [$"TenantIntegrations:{A:D}:Channex:ApiKey"] = "A-secret",
            [$"TenantIntegrations:{B:D}:Channex:ApiKey"] = "B-secret"
        }).Build();
        await using var host = await Host();
        foreach (var id in new[] { A, B })
        {
            await using var scope = host.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(id);
            var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
            Assert.Equal(id == A ? "A-secret" : "B-secret", TenantIntegrationOptions.Read<ChannexOptions>(config, tenant, "Channex").ApiKey);
            Assert.Empty(TenantIntegrationOptions.Read<IyzicoSettings>(config, tenant, "Iyzico").SecretKey);
            Assert.Empty(TenantIntegrationOptions.Read<SmtpSettings>(config, tenant, "SmtpSettings").Password);
        }
        Assert.Throws<InvalidOperationException>(() => TenantIntegrationOptions.Read<ChannexOptions>(config, new TenantContext(), "Channex"));
        Assert.Empty(TenantIntegrationOptions.Read<ChannexOptions>(config, SingleTenantCompatibility.CreateContext(), "Channex").ApiKey);
        config["Tenancy:EnableMultiTenantHosting"] = "false";
        Assert.Equal("global-secret", TenantIntegrationOptions.Read<ChannexOptions>(config, SingleTenantCompatibility.CreateContext(), "Channex").ApiKey);
    }

    [Fact]
    public async Task CopiedSmtpCiphertextCannotBeDecryptedByAnotherHotel()
    {
        await using var host = await Host();
        var protection = new EphemeralDataProtectionProvider();
        await using var first = host.CreateAsyncScope();
        await first.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(A);
        var settingsA = first.ServiceProvider.GetRequiredService<ISiteSettingService>();
        var mailA = new MailConfigurationService(settingsA, Options.Create(new SmtpSettings()), protection, first.ServiceProvider.GetRequiredService<ITenantContext>());
        await mailA.SaveSettingsAsync(new SmtpSettings { Host = "smtp.example.test" }, "A-password");
        Assert.Equal("A-password", (await mailA.GetSettingsAsync()).Password);
        await using var second = host.CreateAsyncScope();
        await second.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(B);
        var settingsB = second.ServiceProvider.GetRequiredService<ISiteSettingService>();
        await settingsB.SetValueAsync("smtp_password_protected", await settingsA.GetValueAsync("smtp_password_protected"));
        var mailB = new MailConfigurationService(settingsB, Options.Create(new SmtpSettings()), protection, second.ServiceProvider.GetRequiredService<ITenantContext>());
        Assert.Empty((await mailB.GetSettingsAsync()).Password);
    }

    [Fact]
    public async Task BoundedDispatcherLetsAnotherHotelFinishWhileOneIsSlow()
    {
        await using var host = await Host(concurrency: 2);
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var running = host.GetRequiredService<TenantJobDispatcher>().RunAsync("overlap", async (sp, ct) =>
        {
            var id = sp.GetRequiredService<ITenantContext>().Tenant.Id;
            if (id == A)
            {
                slowStarted.SetResult();
                await releaseSlow.Task.WaitAsync(ct);
            }
            else
            {
                await slowStarted.Task.WaitAsync(ct);
                otherFinished.SetResult();
            }
        }, deadline.Token);
        try
        {
            await otherFinished.Task.WaitAsync(deadline.Token);
            Assert.False(running.IsCompleted);
        }
        finally { releaseSlow.TrySetResult(); await running; }
    }

    [Fact]
    public async Task TenantBudgetCancelsCooperativeWorkAndContinuesToNextHotel()
    {
        await using var host = await Host(timeoutSeconds: 1);
        var visited = new List<Guid>();
        await host.GetRequiredService<TenantJobDispatcher>().RunAsync("budget", async (sp, ct) =>
        {
            var probe = sp.GetRequiredService<ScopedProbe>();
            visited.Add(probe.Id);
            if (probe.Id == A) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }, default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new[] { A, B }, visited);
    }

    [Theory]
    [InlineData(0, 300)]
    [InlineData(17, 300)]
    [InlineData(1, 0)]
    [InlineData(1, 3601)]
    public async Task DispatcherRejectsInvalidResourceBudgets(int concurrency, int timeoutSeconds)
    {
        await using var host = await Host(concurrency: concurrency, timeoutSeconds: timeoutSeconds);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.GetRequiredService<TenantJobDispatcher>()
            .RunAsync("invalid", (_, _) => throw new Exception("Must not execute"), default));
    }

    // H-1: the failure line named neither the hotel nor the Channex reason. The reason is passed only for
    // ChannexStagingException (code-built text); any other exception still logs its type alone.
    [Fact]
    public async Task FailedChannexJobLogsTheHotelAndOnlyTheCodeBuiltReason()
    {
        await using var host = await Host();
        var logger = new CapturingLogger();
        var dispatcher = new TenantJobDispatcher(host.GetRequiredService<IServiceScopeFactory>(),
            host.GetRequiredService<IConfiguration>(), logger);
        const string reason = "Channex HTTP 422 (validation_error). API erişimini ve gönderilen alanları kontrol edin.";
        await dispatcher.RunAsync("ChannexWorker", (services, _) =>
        {
            if (services.GetRequiredService<ITenantContext>().Tenant.Id == A)
                throw new ChannexStagingException(reason, true, 422, "validation_error");
            throw new InvalidOperationException("remote body with a secret");
        }, default);

        Assert.Equal(2, logger.Errors.Count);
        var channex = logger.Errors.Single(e => Equals(e["TenantId"], A));
        Assert.Equal("Tenant job failed: {Job}, {TenantId}, {ErrorType}, {Reason}", channex["{OriginalFormat}"]);
        Assert.Equal("ChannexWorker", channex["Job"]);
        Assert.Equal(nameof(ChannexStagingException), channex["ErrorType"]);
        Assert.Equal(reason, channex["Reason"]);
        var other = logger.Errors.Single(e => Equals(e["TenantId"], B));
        Assert.Equal(nameof(InvalidOperationException), other["ErrorType"]);
        Assert.Null(other["Reason"]);
    }

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<TenantJobDispatcher>
    {
        public List<Dictionary<string, object?>> Errors { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel != Microsoft.Extensions.Logging.LogLevel.Error) return;
            lock (Errors)
                Errors.Add((state as IEnumerable<KeyValuePair<string, object?>> ?? []).ToDictionary(p => p.Key, p => p.Value));
        }
    }

    private static async Task<ServiceProvider> Host(bool multi = true, int concurrency = 1, int timeoutSeconds = 300)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Tenancy:EnableMultiTenantHosting"] = multi.ToString(),
                ["Tenancy:Jobs:MaxConcurrency"] = concurrency.ToString(),
                ["Tenancy:Jobs:TenantTimeoutSeconds"] = timeoutSeconds.ToString()
            }).Build());
        services.AddScoped<TenantContext>(_ => multi ? new TenantContext() : SingleTenantCompatibility.CreateContext());
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
        var database = Guid.NewGuid().ToString();
        services.AddDbContext<ApplicationDbContext>(o => o.UseInMemoryDatabase(database));
        services.AddScoped<TenantCatalogService>();
        services.AddScoped<TenantAccessService>();
        services.AddSingleton<TenantJobDispatcher>();
        services.AddScoped<ScopedProbe>();
        services.AddScoped<TenantMemoryCache>();
        services.AddScoped<TenantAvailabilityCache>();
        services.AddScoped<ISiteSettingService, SiteSettingService>();
        services.AddScoped<IBlockedDateService, BlockedDateService>();
        services.AddScoped<ReservationExpiryJob>();
        services.AddScoped<ICalSyncService>();
        services.AddSingleton<IcalCalls>();
        services.AddScoped<IReservationNotificationService, NoNotifications>();
        var host = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        await using var scope = host.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        db.Tenants.AddRange(new Tenant { Id = A, Slug = "a", Name = "A", IsActive = true }, new Tenant { Id = B, Slug = "b", Name = "B", IsActive = true },
            new Tenant { Id = Inactive, Slug = "inactive", Name = "Inactive", IsActive = false });
        await db.SaveChangesAsync();
        return host;
    }

    private sealed class ScopedProbe(ITenantContext tenant) : IDisposable
    {
        public Guid Id { get; } = tenant.Tenant.Id;
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private sealed class IcalCalls
    {
        public List<Guid> Ids { get; } = new();
    }

    private sealed class NoNotifications : IReservationNotificationService
    {
        public NoNotifications(ITenantContext tenant, IcalCalls calls) => calls.Ids.Add(tenant.Tenant.Id);
        public Task NotifyNewReservationAsync(int id, string? lang = null, bool isUpdate = false) => Task.CompletedTask;
        public Task NotifyGroupReservationAsync(List<int> ids, string? lang = null, bool isUpdate = false) => Task.CompletedTask;
        public Task NotifyStatusChangedAsync(int id, string oldStatus, string newStatus, string? lang = null) => Task.CompletedTask;
        public Task SendCheckInRemindersAsync() => Task.CompletedTask;
        public Task NotifyICalReservationAsync(int id, string source, bool isCancelled) => Task.CompletedTask;
        public Task NotifyBookingBlockedDateAsync(string code, string name, DateTime start, DateTime end, string url) => Task.CompletedTask;
        public Task NotifyAgencyCancellationAsync(int reservationId) => Task.CompletedTask;
        public Task SendAgencyReservationNotificationAsync(string email, string agency, string room, DateTime start, DateTime end, string guest, int count, bool breakfast, int id, bool autoConfirmed = false) => Task.CompletedTask;
    }
}
