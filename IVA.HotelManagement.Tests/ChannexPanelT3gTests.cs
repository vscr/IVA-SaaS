using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Web.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// T3g: Channex sihirbazı Heritage "Kanal Yönetimi" düzeninde. Ekran durumu yerel kayıtlardan okunur (Channex'e istek yok);
// kurtarma formu otelin saatiyle gönderilir ve R1A kilidi/aktivasyon denetimi altında UTC'ye çevrilerek çalışır.
public sealed partial class ChannexEnvironmentTests
{
    [Fact]
    public async Task T3gIndexReportsSetupStateFromLocalRowsOnly()
    {
        var handler = new Recorder();
        await using var provider = Services(handler);
        await SeedAsync(provider);
        await using (var scope = await TenantScopeAsync(provider))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var tenant = await db.Tenants.SingleAsync(t => t.Id == TenantId);
            tenant.TimeZoneId = "Europe/Istanbul";
            var active = new Room { RoomCode = "101", Name = "Deniz", Capacity = 2, BasePrice = 1000, IsActive = true };
            var inactive = new Room { RoomCode = "102", Name = "Kapalı", Capacity = 2, BasePrice = 1000, IsActive = false };
            db.Rooms.AddRange(active, inactive);
            await db.SaveChangesAsync();
            var type = await db.ChannelRoomTypes.SingleAsync();
            db.ChannelRoomTypeMembers.AddRange(
                new ChannelRoomTypeMember { ChannelRoomTypeId = type.Id, RoomId = active.Id, IsActive = true },
                new ChannelRoomTypeMember { ChannelRoomTypeId = type.Id, RoomId = inactive.Id, IsActive = true });
            var connection = await db.ChannelConnections.SingleAsync();
            db.ChannexSyncStates.Add(new ChannexSyncState
            {
                ChannelConnectionId = connection.Id, LastFullPushAt = DateTime.UtcNow.AddHours(-2),
                LastReadbackAt = DateTime.UtcNow.AddHours(-1), LastReadbackStatus = "full", LastFeedPollAt = DateTime.UtcNow.AddHours(-1)
            });
            var reservation = new Reservation { RoomId = active.Id, GuestName = "OTA Misafir", CheckInDate = DateTime.Today.AddDays(3), CheckOutDate = DateTime.Today.AddDays(5) };
            db.Reservations.Add(reservation);
            await db.SaveChangesAsync();
            db.ChannelBookingRevisions.Add(new ChannelBookingRevision
            {
                ChannelConnectionId = connection.Id, ReservationId = reservation.Id, ExternalRevisionId = "rev-1", ExternalBookingId = "book-1",
                UniqueBookingId = "BDC-1", OtaReservationCode = "BDC-1", ChannelCode = "channex", Status = ChannelBookingRevisionStatus.New,
                ReceivedAt = DateTime.UtcNow.AddHours(-3), ProcessedAt = DateTime.UtcNow.AddHours(-3), AcknowledgedAt = DateTime.UtcNow.AddHours(-3)
            });
            db.ChannelSyncIssues.AddRange(
                new ChannelSyncIssue { ChannelConnectionId = connection.Id, IssueType = "overbooking", ExternalReference = "book-1", Message = "Çakışma", Severity = ChannelSyncIssueSeverity.Error },
                new ChannelSyncIssue { ChannelConnectionId = connection.Id, IssueType = "ack_error", ExternalReference = "rev-1", Message = "ACK", Severity = ChannelSyncIssueSeverity.Error });
            await db.SaveChangesAsync();
        }

        await using var view = await TenantScopeAsync(provider);
        var result = Assert.IsType<ViewResult>(await Controller(view.ServiceProvider).Index(default));
        var model = Assert.IsType<ChannexOperationsViewModel>(result.Model);

        Assert.True(model.Configured);
        Assert.True(model.PlatformActive);
        Assert.Equal("Hotel", model.PropertyName);
        Assert.Equal((1, 1, 1, 1), (model.ActiveRoomCount, model.RoomTypeCount, model.SyncedRoomTypeCount, model.SyncedRoomCount));
        Assert.True(model.ContentDone && model.PushDone && model.VerifyDone);
        Assert.Equal((4, 0), (model.PendingJobCount, model.FailedJobCount)); // Two ARI jobs and two durable calendar changes.
        Assert.True(model.FeedStale);
        Assert.Equal(TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul").Id, model.HotelTimeZone.Id);
        // Uyarının referansı rezervasyon ya da revizyon kimliği olabilir; ikisi de PMS kaydına bağlanır.
        var reservationId = Assert.Single(model.Revisions).ReservationId;
        Assert.Equal(reservationId, model.ReservationByReference["book-1"]);
        Assert.Equal(reservationId, model.ReservationByReference["rev-1"]);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task T3gIndexDoesNotMarkStepsDoneWithoutSyncedRoomTypeOrReadback()
    {
        var handler = new Recorder();
        await using var provider = Services(handler);
        await SeedAsync(provider);
        await using (var scope = await TenantScopeAsync(provider))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            // Uzak kimliği olmayan, odası olan bir tip: içerik henüz gönderilmemiş sayılır.
            var room = new Room { RoomCode = "201", Name = "Bahçe", Capacity = 2, BasePrice = 900, IsActive = true };
            db.Rooms.Add(room);
            var type = await db.ChannelRoomTypes.SingleAsync();
            type.ExternalRoomTypeId = null;
            await db.SaveChangesAsync();
            db.ChannelRoomTypeMembers.Add(new ChannelRoomTypeMember { ChannelRoomTypeId = type.Id, RoomId = room.Id, IsActive = true });
            var connection = await db.ChannelConnections.SingleAsync();
            db.ChannexSyncStates.Add(new ChannexSyncState { ChannelConnectionId = connection.Id,
                LastReadbackStatus = "partial", LastFeedPollAt = DateTime.UtcNow.AddHours(-2) });
            var tenant = await db.Tenants.SingleAsync(t => t.Id == TenantId);
            tenant.ChannexWebhookEnabled = false;
            tenant.ChannexWebhookLastError = "Channex HTTP 401 (unauthorized). API erişimini ve gönderilen alanları kontrol edin.";
            await db.SaveChangesAsync();
        }

        await using var view = await TenantScopeAsync(provider);
        var model = Assert.IsType<ChannexOperationsViewModel>(Assert.IsType<ViewResult>(await Controller(view.ServiceProvider).Index(default)).Model);

        Assert.False(model.PlatformActive);
        Assert.Equal("Bağlantı hatası", model.PlatformStatusText);
        // Ham hata (HTTP 401) otel sahibine gösterilmez; sade metin (Plan #7). Platform kendi kaydını gösterir.
        Assert.Equal(IVA.HotelManagement.Web.Infrastructure.ChannelProblemNotice.Owner, model.PlatformStatusDetail);
        Assert.Equal((1, 0, 0), (model.RoomTypeCount, model.SyncedRoomTypeCount, model.SyncedRoomCount));
        Assert.False(model.ContentDone || model.PushDone || model.VerifyDone);
        // Aktif değilken akış gecikmesi kesinti sayılmaz (zaten okunmuyor).
        Assert.False(model.FeedStale);
        Assert.Empty(handler.Requests);
    }

    // Kurtarma R1A kilidini (PostgreSQL oturum kilidi) ve aktivasyon denetimini gerçekten alır.
    [TenantDataIsolationTests.LocalSqlFact]
    public Task T3gRecoverConvertsHotelLocalTimeToUtcUnderActivationGuard() => WithPostgresAsync(async (provider, handler, _) =>
    {
        string? revisionsPath = null;
        DateTime utc = default;
        handler.BeforeResponse = (request, _) =>
        {
            var path = request.RequestUri!.PathAndQuery.Replace("/api/v1/", "");
            if (!path.StartsWith("booking_revisions?", StringComparison.Ordinal)) return Task.FromResult<HttpResponseMessage?>(null);
            revisionsPath = path;
            return Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { data = new object[]
                {
                    new { id = "11111111-1111-4111-8111-111111111111", attributes = new
                        { property_id = PropertyId, inserted_at = utc.AddMinutes(-1).ToString("O") } },
                    new { id = "22222222-2222-4222-8222-222222222222", attributes = new
                        { property_id = "55555555-5555-4555-8555-555555555555", inserted_at = utc.AddMinutes(1).ToString("O") } }
                }, meta = new { page = 1, limit = 100, total = 2 } }))
            });
        };
        await SeedAsync(provider);
        await using (var scope = await TenantScopeAsync(provider))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.Tenants.SingleAsync(t => t.Id == TenantId)).TimeZoneId = "Europe/Istanbul";
            await db.SaveChangesAsync();
        }
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul");
        utc = DateTime.UtcNow.AddHours(-2);
        utc = new DateTime(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, 0, DateTimeKind.Utc);
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, zone);

        await using var run = await TenantScopeAsync(provider);
        var controller = Controller(run.ServiceProvider);
        await controller.Recover(null, default, DateTime.SpecifyKind(local, DateTimeKind.Unspecified));

        Assert.Null(controller.TempData["ChannexError"]);
        Assert.Equal("Kesinti sonrası kurtarma tamamlandı: 0 revizyon incelendi, 0 yeni gelen kutusu kaydı. Gelen kutusunu kontrol edin.", controller.TempData["ChannexMessage"]);
        Assert.StartsWith("booking_revisions?", revisionsPath);
        Assert.Empty(await run.ServiceProvider.GetRequiredService<ApplicationDbContext>().ChannelBookingRevisions.ToListAsync());
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task RecoverFindsModificationOfBookingCreatedBeforeOutage() => WithPostgresAsync(async (provider, handler, _) =>
    {
        await SeedAsync(provider);
        var outage = DateTimeOffset.UtcNow.AddHours(-1);
        const string revised = "33333333-3333-4333-8333-333333333333";
        handler.BeforeResponse = (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            object body = path.EndsWith("/ack", StringComparison.Ordinal)
                ? new { data = new { } }
                : new { data = new object[]
                {
                    new { id = revised, attributes = new { property_id = PropertyId,
                        inserted_at = outage.AddMinutes(1).ToString("O"),
                        booking_id = "44444444-4444-4444-8444-444444444444", status = "modified",
                        ota_name = "Booking.com", ota_reservation_code = "STG-OLD-BOOKING",
                        currency = "TRY", rooms = Array.Empty<object>() } },
                    new { id = "55555555-5555-4555-8555-555555555555", attributes = new { property_id = PropertyId,
                        inserted_at = outage.AddMinutes(-1).ToString("O"),
                        booking_id = "44444444-4444-4444-8444-444444444444", status = "new",
                        ota_name = "Booking.com", ota_reservation_code = "STG-OLD-BOOKING",
                        currency = "TRY", rooms = Array.Empty<object>() } }
                }, meta = new { total = 2, limit = 100 } };
            return Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(JsonSerializer.Serialize(body)) });
        };

        await using var run = await TenantScopeAsync(provider);
        var controller = Controller(run.ServiceProvider);
        await controller.Recover(outage, default);

        Assert.Null(controller.TempData["ChannexError"]);
        Assert.Equal("Kesinti sonrası kurtarma tamamlandı: 1 revizyon incelendi, 1 yeni gelen kutusu kaydı. Gelen kutusunu kontrol edin.",
            controller.TempData["ChannexMessage"]);
        var db = run.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var revision = Assert.Single(await db.ChannelBookingRevisions.ToListAsync());
        Assert.Equal(revised, revision.ExternalRevisionId);
        Assert.NotNull(revision.AcknowledgedAt);
        Assert.DoesNotContain(handler.Requests, r => r.Path.StartsWith("bookings?", StringComparison.Ordinal));
    });

    [Fact]
    public async Task T3gRecoverWithoutStartOrWhileInactiveCallsNoOne()
    {
        var handler = new Recorder();
        await using var provider = Services(handler);
        await SeedAsync(provider);

        await using (var scope = await TenantScopeAsync(provider))
        {
            var controller = Controller(scope.ServiceProvider);
            await controller.Recover(null, default);
            Assert.Equal("Geçerli bir kesinti başlangıcı girin.", controller.TempData["ChannexError"]);
        }

        await using (var scope = await TenantScopeAsync(provider))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.Tenants.SingleAsync(t => t.Id == TenantId)).ChannexWebhookEnabled = false;
            await db.SaveChangesAsync();
        }
        await using (var scope = await TenantScopeAsync(provider))
        {
            var controller = Controller(scope.ServiceProvider);
            await controller.Recover(null, default, DateTime.Now.AddHours(-1));
            Assert.NotNull(controller.TempData["ChannexError"]);
            Assert.Null(controller.TempData["ChannexMessage"]);
        }
        Assert.Empty(handler.Requests);
    }
}
