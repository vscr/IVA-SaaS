using System.Data.Common;
using System.Net;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Controllers;
using IVA.HotelManagement.Web.Models;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Paket formu ile Channex aç/kapa aynı kilitte koordine edilir: başarı mesajı kaydedilmiş yetki ve webhook durumuyla uyuşur.
public sealed partial class ChannexEnvironmentTests
{
    private const string PackageSaved = "Otelin paketi ve modülleri güncellendi.";
    private const string LockBusy = "Başka bir Channex işlemi çalışıyor";

    // Araya giren istek, form Channex durumunu ilk okuduktan sonra tamamlanır.
    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public Task PackageSaveAppliesSelectionWhenChannexChangedAfterFirstRead(bool startOpen, bool wanted)
    {
        var race = new PackageRace();
        return WithPostgresAsync(async (provider, _, _) =>
        {
            await SeedPackageTenantAsync(provider, startOpen);
            race.OnFirstTenantRead = () => CompeteAsync(provider, startOpen);
            await using var scope = provider.CreateAsyncScope();
            var controller = PackageController(scope.ServiceProvider);

            await controller.SetModules(TenantId, TenantPackages.Premium, Selection(wanted), default);

            Assert.True(race.ReadFired);
            Assert.NotNull(controller.TempData["PlatformMessage"]);
            Assert.Null(controller.TempData["PlatformError"]);
            // Paket Channex'i yalnız kapatır; rakibin kapattığı Channex'i yeniden açmaz.
            await AssertChannexAsync(provider, wanted, enabled: false);
        }, interceptors: race);
    }

    // Paket işlemi kilitteyken gelen istek çakışma alır; paket tamamlanır, sonraki deneme kendi durumunu uygular.
    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public Task CompetingRequestIsRefusedWhilePackageSaveHoldsTheLock(bool startOpen, bool wanted)
    {
        var race = new PackageRace();
        return WithPostgresAsync(async (provider, _, _) =>
        {
            await SeedPackageTenantAsync(provider, startOpen);
            var refused = false;
            race.OnFirstSave = async () =>
            {
                var conflict = await Assert.ThrowsAsync<ChannexStagingException>(() => CompeteAsync(provider, startOpen));
                Assert.Contains(LockBusy, conflict.Message);
                refused = true;
            };
            await using (var scope = provider.CreateAsyncScope())
            {
                var controller = PackageController(scope.ServiceProvider);
                await controller.SetModules(TenantId, TenantPackages.Premium, Selection(wanted), default);
                Assert.NotNull(controller.TempData["PlatformMessage"]);
            }
            Assert.True(refused);
            await AssertChannexAsync(provider, wanted);

            await CompeteAsync(provider, startOpen);
            await AssertChannexAsync(provider, !wanted);
        }, interceptors: race);
    }

    // Başka Channex işlemi kilitteyken form başarı bildirmez, hiçbir şeyi değiştirmez ve yeniden denenebilir.
    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task PackageSaveReportsConflictWithoutSuccessWhileAnotherOperationHoldsTheLock(bool startOpen, bool wanted) =>
        WithPostgresAsync(async (provider, _, _) =>
        {
            await SeedPackageTenantAsync(provider, startOpen);
            await using (var holder = await TenantScopeAsync(provider))
            {
                await using var gate = new ChannexDatabaseLock(holder.ServiceProvider.GetRequiredService<ApplicationDbContext>());
                await gate.AcquireAsync(default);
                await using var scope = provider.CreateAsyncScope();
                var controller = PackageController(scope.ServiceProvider);

                var result = await controller.SetModules(TenantId, TenantPackages.Premium, Selection(wanted), default);

                var model = Assert.IsType<PlatformDetailViewModel>(Assert.IsType<ViewResult>(result).Model);
                Assert.Contains(LockBusy, model.ErrorMessage);
                Assert.Null(controller.TempData["PlatformMessage"]);
                Assert.Null(controller.TempData["PlatformError"]);
            }
            await AssertChannexAsync(provider, startOpen);
            Assert.Equal(TenantPackages.Premium, await PackageAsync(provider));

            await using var retry = provider.CreateAsyncScope();
            var retried = PackageController(retry.ServiceProvider);
            await retried.SetModules(TenantId, TenantPackages.Premium, Selection(wanted), default);
            Assert.NotNull(retried.TempData["PlatformMessage"]);
            await AssertChannexAsync(provider, wanted, enabled: startOpen && wanted);
        });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task StandardPackageClosesChannexLocallyAndRemoteCloseFailureStaysRetryable() =>
        WithPostgresAsync(async (provider, handler, _) =>
        {
            await SeedPackageTenantAsync(provider, true);
            handler.BeforeResponse = (request, _) => Task.FromResult(request.Method == HttpMethod.Put
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") } : null);
            await using (var scope = provider.CreateAsyncScope())
            {
                var controller = PackageController(scope.ServiceProvider);
                await controller.SetModules(TenantId, TenantPackages.Standard, Selection(true), default);
                Assert.Equal(PackageSaved, controller.TempData["PlatformMessage"]);
                Assert.StartsWith("Channex yerelde kapatıldı; uzak webhook kapatılamadı: ", (string)controller.TempData["PlatformError"]!);
            }
            await AssertChannexAsync(provider, false);
            Assert.Equal(TenantPackages.Standard, await PackageAsync(provider));
            Assert.Equal((NewWebhookId, true), await RemoteStateAsync(provider)); // Yeniden deneme için kimlik korunur.

            handler.BeforeResponse = null;
            var retried = await provider.GetRequiredService<ChannexActivationService>().DisableAsync(TenantId);
            Assert.Equal(ChannexActivationState.Off, retried.State);
            Assert.Null(retried.LastError);
            Assert.False((await RemoteStateAsync(provider)).HasError);
        });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task SelectingChannexOnlyGrantsAndSetupFailureStaysRetryable() =>
        WithPostgresAsync(async (provider, handler, _) =>
        {
            await SeedPackageTenantAsync(provider, false);
            await using (var scope = provider.CreateAsyncScope())
            {
                var controller = PackageController(scope.ServiceProvider);
                await controller.SetModules(TenantId, TenantPackages.Premium, Selection(true), default);
                Assert.Equal(PackageSaved, controller.TempData["PlatformMessage"]);
            }
            await AssertChannexAsync(provider, true, enabled: false);
            Assert.Empty(handler.Requests);

            var channex = provider.GetRequiredService<ChannexActivationService>();
            handler.BeforeResponse = (request, _) => Task.FromResult(request.Method == HttpMethod.Post
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") } : null);
            Assert.Equal(ChannexActivationState.ConnectionError, (await channex.RefreshAsync(TenantId)).State);
            await AssertChannexAsync(provider, true, enabled: false);

            handler.BeforeResponse = null;
            Assert.Equal(ChannexActivationState.Active, (await channex.RefreshAsync(TenantId)).State);
            await AssertChannexAsync(provider, true);
        });

    private static string[] Selection(bool channex) => channex ? [ModuleKeys.ChannelChannex] : [];

    private static Task CompeteAsync(ServiceProvider provider, bool startOpen)
    {
        var channex = provider.GetRequiredService<ChannexActivationService>();
        return startOpen ? channex.DisableAsync(TenantId) : channex.EnableAsync(TenantId);
    }

    private static async Task SeedPackageTenantAsync(ServiceProvider provider, bool open)
    {
        await using (var seed = provider.CreateAsyncScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Tenants.Add(new Tenant
            {
                Id = TenantId, Slug = "hotel", Name = "Hotel", IsActive = true, PackageName = TenantPackages.Premium,
                Domains = [new TenantDomain { Host = "hotel.example.test", IsPrimary = true, VerifiedAt = DateTime.UtcNow }]
            });
            await db.SaveChangesAsync();
        }
        await using (var tenant = await TenantScopeAsync(provider))
            await tenant.ServiceProvider.GetRequiredService<TenantIntegrationStore>().SaveChannexPlatformSettingsAsync(new ChannexOptions
            {
                Enabled = true, ApiKey = StagingKey, PropertyId = PropertyId,
                TimeZoneId = "Europe/Istanbul", HorizonDays = 90, WebhookSecret = new string('s', 40)
            });
        if (open) await provider.GetRequiredService<ChannexActivationService>().EnableAsync(TenantId);
        await AssertChannexAsync(provider, open);
    }

    private static async Task AssertChannexAsync(ServiceProvider provider, bool expected, bool? enabled = null)
    {
        await using var verify = provider.CreateAsyncScope();
        var tenant = await verify.ServiceProvider.GetRequiredService<ApplicationDbContext>().Tenants.AsNoTracking().SingleAsync(t => t.Id == TenantId);
        Assert.Equal(expected, ModuleKeys.ReadAllowed(tenant.AllowedModulesJson).Contains(ModuleKeys.ChannelChannex));
        Assert.Equal(enabled ?? expected, tenant.ChannexWebhookEnabled);
    }

    private static async Task<string?> PackageAsync(ServiceProvider provider)
    {
        await using var verify = provider.CreateAsyncScope();
        return await verify.ServiceProvider.GetRequiredService<ApplicationDbContext>().Tenants.AsNoTracking()
            .Where(t => t.Id == TenantId).Select(t => t.PackageName).SingleAsync();
    }

    private static async Task<(string? ExternalId, bool HasError)> RemoteStateAsync(ServiceProvider provider)
    {
        await using var verify = provider.CreateAsyncScope();
        var tenant = await verify.ServiceProvider.GetRequiredService<ApplicationDbContext>().Tenants.AsNoTracking().SingleAsync(t => t.Id == TenantId);
        return (tenant.ChannexWebhookExternalId, !string.IsNullOrWhiteSpace(tenant.ChannexWebhookLastError));
    }

    private static PlatformController PackageController(IServiceProvider services)
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("platform.example.test");
        return new PlatformController(services.GetRequiredService<TenantCatalogService>(), null!,
            services.GetRequiredService<ChannexActivationService>())
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new NoTempData())
        };
    }

    // İki yarış noktası tek seferlik çalışır: ilk Tenants okuması ve ilk SaveChanges.
    private sealed class PackageRace : SaveChangesInterceptor, IDbCommandInterceptor
    {
        public Func<Task>? OnFirstTenantRead { get; set; }
        public Func<Task>? OnFirstSave { get; set; }
        public bool ReadFired { get; private set; }

        public async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken ct = default)
        {
            if (OnFirstTenantRead is { } hook && command.CommandText.Contains("\"Tenants\"", StringComparison.Ordinal))
            {
                OnFirstTenantRead = null;
                ReadFired = true;
                await hook();
            }
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (OnFirstSave is { } hook)
            {
                OnFirstSave = null;
                await hook();
            }
            return result;
        }
    }
}
