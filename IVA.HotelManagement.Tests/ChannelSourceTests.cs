using System.Net;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Web.Controllers.Admin;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IVA.HotelManagement.Tests;

// A hotel takes OTA records from one source. The platform owns the connection, the hotel owns the choice.
public sealed partial class ChannexEnvironmentTests
{
    [Fact]
    public async Task ChoosingChannexTurnsIcalOffOnlyAfterSetupSucceeds()
    {
        var handler = new Recorder();
        await using var provider = Services(handler);
        await SeedSourceAsync(provider, channexOn: false, icalOn: true);
        await using var scope = await TenantScopeAsync(provider);

        var result = await Source(scope.ServiceProvider).ChangeAsync(ChannelSource.Channex, confirmed: false);

        Assert.True(result.Changed);
        var overview = await Source(scope.ServiceProvider).GetAsync();
        Assert.Equal(ChannelSource.Channex, overview.Current);
        Assert.Equal("false", await IcalSettingAsync(scope.ServiceProvider));
    }

    [Fact]
    public async Task ChannexFailureLeavesIcalRunning()
    {
        var handler = new Recorder
        {
            BeforeResponse = (request, _) => Task.FromResult(request.Method == HttpMethod.Post
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") } : null)
        };
        await using var provider = Services(handler);
        await SeedSourceAsync(provider, channexOn: false, icalOn: true);
        await using var scope = await TenantScopeAsync(provider);

        var result = await Source(scope.ServiceProvider).ChangeAsync(ChannelSource.Channex, confirmed: false);

        Assert.False(result.Changed);
        Assert.NotNull(result.Error);
        Assert.Equal("true", await IcalSettingAsync(scope.ServiceProvider));
        var overview = await Source(scope.ServiceProvider).GetAsync();
        Assert.Equal(ChannelSource.Ical, overview.Current);
        Assert.Equal(ChannexActivationState.ConnectionError, overview.Channex.State);
        // Teknik neden yalnız Detail'de (günlük/platform); sahibe giden metin HTTP kodu taşımaz.
        Assert.DoesNotContain("HTTP", result.Error);
        Assert.Contains("HTTP 503", result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task OwnerSeesAPlainChannelProblemNotTheRawChannexError(HttpStatusCode status)
    {
        var handler = new Recorder
        {
            BeforeResponse = (request, _) => Task.FromResult(request.Method == HttpMethod.Post
                ? new HttpResponseMessage(status) { Content = new StringContent("{}") } : null)
        };
        await using var provider = Services(handler);
        await SeedSourceAsync(provider, channexOn: false, icalOn: true);
        await using var scope = await TenantScopeAsync(provider);
        var http = new DefaultHttpContext();
        var controller = new ChannelSourceController(Source(scope.ServiceProvider), NullLogger<ChannelSourceController>.Instance)
        {
            TempData = new TempDataDictionary(http, NotificationDeliveryTests.Stub.For<ITempDataProvider>(_ => new Dictionary<string, object>()))
        };

        await controller.Change(ChannelSource.Channex, confirmRecords: false, default);

        var shown = string.Join(" | ", controller.TempData.Values.Select(v => v?.ToString()));
        Assert.Contains("Destek ekibine bildirin.", shown);
        Assert.DoesNotContain("HTTP", shown);
        Assert.DoesNotContain(((int)status).ToString(), shown);
        Assert.DoesNotContain(ChannexCycleHealth.ApiKeyError, shown);
        Assert.False(controller.TempData.ContainsKey("ErrorDetail"));
        // Kalıcı bağlantı durumu da sahibe tek sade cümleyle çevrilir.
        var overview = await Source(scope.ServiceProvider).GetAsync();
        Assert.False(string.IsNullOrWhiteSpace(overview.Channex.LastError));
        Assert.Equal(ChannelProblemNotice.Owner, ChannelProblemNotice.ForOwner(overview.Channex.LastError));
        Assert.Null(ChannelProblemNotice.ForOwner(" "));
    }

    [Fact]
    public async Task IncompleteConnectionCannotBeChosenAndCallsNoOne()
    {
        var handler = new Recorder();
        await using var provider = Services(handler);
        await SeedSourceAsync(provider, channexOn: false, icalOn: true, connection: false);
        await using var scope = await TenantScopeAsync(provider);

        var result = await Source(scope.ServiceProvider).ChangeAsync(ChannelSource.Channex, confirmed: false);

        // Sahip tek sade cümle görür; eksiklerin teknik listesi yalnız Detail (günlük) ve platform kurulum ekranında.
        Assert.Equal(ChannelProblemNotice.SetupPending, result.Error);
        Assert.StartsWith("Channex kurulumu tamamlanmadı", result.Detail);
        Assert.Empty(handler.Requests);
        Assert.Equal("true", await IcalSettingAsync(scope.ServiceProvider));
    }

    [Fact]
    public async Task ChoosingIcalStopsChannexButKeepsTheGrantAndTheConnection()
    {
        await using var provider = Services(new Recorder());
        await SeedSourceAsync(provider, channexOn: true, icalOn: false);
        await using var scope = await TenantScopeAsync(provider);

        var result = await Source(scope.ServiceProvider).ChangeAsync(ChannelSource.Ical, confirmed: false);

        Assert.True(result.Changed);
        var overview = await Source(scope.ServiceProvider).GetAsync();
        Assert.Equal(ChannelSource.Ical, overview.Current);
        Assert.True(overview.Channex.ModuleGranted);
        Assert.Empty(overview.Channex.Missing);
        Assert.Equal("true", await IcalSettingAsync(scope.ServiceProvider));
    }

    [Fact]
    public async Task OpenRecordsOfTheOtherSourceNeedConfirmationAndStayUntouched()
    {
        var handler = new Recorder();
        await using var provider = Services(handler);
        await SeedSourceAsync(provider, channexOn: false, icalOn: true);
        await using var scope = await TenantScopeAsync(provider);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var room = new Room { RoomCode = "101", Name = "101", Capacity = 2, BasePrice = 100 };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        var future = DateTime.UtcNow.Date.AddDays(10);
        db.Reservations.Add(new Reservation { RoomId = room.Id, GuestName = "iCal", CheckInDate = future, CheckOutDate = future.AddDays(2),
            Status = ReservationStatus.Confirmed, ExternalId = "airbnb-uid", ImportOwner = ICalSyncService.AirbnbImportOwner });
        db.BlockedDates.Add(new BlockedDate { RoomId = room.Id, Source = "Booking", ExternalId = "booking-uid", StartDate = future, EndDate = future.AddDays(1) });
        await db.SaveChangesAsync();

        var refused = await Source(scope.ServiceProvider).ChangeAsync(ChannelSource.Channex, confirmed: false);

        Assert.True(refused.NeedsConfirmation);
        Assert.Equal(2, refused.RecordsLeftBehind);
        Assert.False(refused.Changed);
        Assert.Empty(handler.Requests);
        Assert.Equal(ChannelSource.Ical, (await Source(scope.ServiceProvider).GetAsync()).Current);

        var moved = await Source(scope.ServiceProvider).ChangeAsync(ChannelSource.Channex, confirmed: true);

        Assert.True(moved.Changed);
        await using var verify = await TenantScopeAsync(provider);
        var after = verify.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var reservation = await after.Reservations.SingleAsync();
        Assert.Equal((ReservationStatus.Confirmed, "airbnb-uid"), (reservation.Status, reservation.ExternalId));
        Assert.Equal(ICalSyncService.AirbnbImportOwner, reservation.ImportOwner);
        Assert.Single(await after.BlockedDates.ToListAsync());
    }

    [Fact]
    public async Task PackageSaveDoesNotReopenChannexTheHotelLeft()
    {
        var handler = new Recorder();
        await using var provider = Services(handler);
        await SeedSourceAsync(provider, channexOn: false, icalOn: true);
        handler.Requests.Clear();

        var applied = await provider.GetRequiredService<ChannexActivationService>()
            .ApplyPackageAsync(TenantId, TenantPackages.Premium, [ModuleKeys.ChannelChannex]);

        Assert.Equal(ChannexPackageAction.None, applied.Action);
        Assert.Equal(ChannexActivationState.SetupPending, applied.Status.State);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task SavingAConnectionDoesNotActivateAHotelThatDidNotChooseChannex()
    {
        var handler = new Recorder();
        await using var provider = Services(handler);
        await SeedSourceAsync(provider, channexOn: false, icalOn: true, connection: false);
        var channex = provider.GetRequiredService<ChannexActivationService>();

        var saved = await channex.SaveConnectionAsync(TenantId, Model(ChannexEnvironment.Staging, StagingKey, false));

        Assert.Null(saved.Error);
        Assert.Empty(handler.Requests);
        var snapshot = await channex.GetConnectionAsync(TenantId);
        Assert.True(snapshot.HasApiKey);
        Assert.True(snapshot.IcalSelected);
        Assert.Equal(PropertyId, snapshot.PropertyId);
        Assert.Equal(ChannexActivationState.SetupPending, (await channex.GetStatusAsync(TenantId)).State);
    }

    private static ChannelSourceService Source(IServiceProvider services)
    {
        var settings = new SiteSettingService(services.GetRequiredService<ApplicationDbContext>());
        return new ChannelSourceService(services.GetRequiredService<ApplicationDbContext>(), new ModuleService(settings), settings,
            services.GetRequiredService<ChannexActivationService>());
    }

    private static Task<string?> IcalSettingAsync(IServiceProvider services) =>
        new SiteSettingService(services.GetRequiredService<ApplicationDbContext>()).GetValueAsync(ChannelSourceGuard.IcalSettingKey);

    private static async Task SeedSourceAsync(ServiceProvider provider, bool channexOn, bool icalOn, bool connection = true)
    {
        await using (var seed = provider.CreateAsyncScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Tenants.Add(new Tenant
            {
                Id = TenantId, Slug = "hotel", Name = "Hotel", IsActive = true, PackageName = TenantPackages.Premium,
                AllowedModulesJson = System.Text.Json.JsonSerializer.Serialize(new[] { ModuleKeys.IcalSync, ModuleKeys.ChannelChannex }),
                Domains = [new TenantDomain { Host = "hotel.example.test", IsPrimary = true, VerifiedAt = DateTime.UtcNow }]
            });
            await db.SaveChangesAsync();
        }
        await using var tenant = await TenantScopeAsync(provider);
        await new SiteSettingService(tenant.ServiceProvider.GetRequiredService<ApplicationDbContext>())
            .SetValueAsync(ChannelSourceGuard.IcalSettingKey, icalOn ? "true" : "false");
        if (connection)
            await tenant.ServiceProvider.GetRequiredService<TenantIntegrationStore>().SaveChannexPlatformSettingsAsync(new ChannexOptions
            {
                Enabled = true, ApiKey = StagingKey, PropertyId = PropertyId,
                TimeZoneId = "Europe/Istanbul", HorizonDays = 90, WebhookSecret = new string('s', 40)
            });
        if (channexOn) await provider.GetRequiredService<ChannexActivationService>().RefreshAsync(TenantId);
    }
}
