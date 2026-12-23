using System.Net;
using System.Text;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// H-1 (06.11.2026, canlı 3393b02): Prova'nın geri okuması Channex'te reddedilince istisna LastReadbackAt yazılmadan
// döngüden çıkıyordu; 15 dakikalık pencere hiç kapanmadı, ChannexWorker her dakika nedeni görünmeyen bir hata yazdı.
public sealed partial class ChannexIntegrationTests
{
    [Fact]
    public async Task RejectedReadbackIsRecordedAndWaitsForTheWindowInsteadOfFailingEveryMinute()
    {
        await using var db = await DatabaseAsync();
        (await db.ChannelRoomTypes.SingleAsync()).ExternalRatePlanId = NewRateId;
        await db.SaveChangesAsync();
        // This scenario starts after planning/sending; pending business events correctly defer read-back.
        foreach (var job in await db.ChannelSyncOutbox.ToListAsync())
            job.Status = Core.Enums.ChannelSyncStatus.Completed;
        await db.SaveChangesAsync();
        var options = Options(); options.HorizonDays = 1;
        var channex = new RejectAvailabilityReadHandler(new PerPersonReadbackHandler(options.Today, "array", "100.00"));
        using var http = new HttpClient(channex);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http),
            Microsoft.Extensions.Options.Options.Create(options));

        var failure = await service.RunReadbackStageAsync(await service.ConnectionAsync(default), default);

        Assert.Equal("Channex HTTP 422 (validation_error). API erişimini ve gönderilen alanları kontrol edin.", failure);
        Assert.Equal(1, channex.AvailabilityReads);
        var state = await db.ChannexSyncStates.AsNoTracking().SingleAsync();
        Assert.Equal("failed", state.LastReadbackStatus);
        Assert.Equal("Geri okuma tamamlanamadı: " + failure, state.LastReadbackError);
        Assert.NotNull(state.LastReadbackAt);
        Assert.True(state.LastReadbackAt > DateTime.UtcNow.AddMinutes(-1));

        // The next minute's cycle: the window is closed, so Channex is not read again and nothing fails.
        Assert.Null(await service.RunReadbackStageAsync(await service.ConnectionAsync(default), default));
        Assert.Equal(1, channex.AvailabilityReads);

        // After the window the read is retried; once Channex answers, the failed badge is replaced.
        var stale = await db.ChannexSyncStates.SingleAsync();
        stale.LastReadbackAt = DateTime.UtcNow.AddMinutes(-16);
        await db.SaveChangesAsync();
        channex.Reject = false;
        Assert.Null(await service.RunReadbackStageAsync(await service.ConnectionAsync(default), default));
        Assert.Equal(2, channex.AvailabilityReads);
        Assert.Equal("full", (await db.ChannexSyncStates.AsNoTracking().SingleAsync()).LastReadbackStatus);
    }

    [Fact]
    public async Task ReadbackWithoutAvailabilityDataIsAFailedVerdictNotAnException()
    {
        await using var db = await DatabaseAsync();
        (await db.ChannelRoomTypes.SingleAsync()).ExternalRatePlanId = NewRateId;
        await db.SaveChangesAsync();
        var options = Options(); options.HorizonDays = 1;
        var channex = new RejectAvailabilityReadHandler(new PerPersonReadbackHandler(options.Today, "array", "100.00"))
            { Reject = false, EmptyAvailability = true };
        using var http = new HttpClient(channex);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http),
            Microsoft.Extensions.Options.Options.Create(options));

        var verdict = await service.VerifyDetailedAsync(await service.ConnectionAsync(default), default);

        Assert.Equal(ChannexReadbackStatus.Failed, verdict.Status);
        Assert.Contains("stok uyuşmuyor", verdict.Summary);
        Assert.Equal("failed", (await db.ChannexSyncStates.SingleAsync()).LastReadbackStatus);
    }

    private sealed class RejectAvailabilityReadHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public bool Reject { get; set; } = true;
        public bool EmptyAvailability { get; init; }
        public int AvailabilityReads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath.Replace("/api/v1/", "");
            if (request.Method != HttpMethod.Get || path != "availability") return base.SendAsync(request, ct);
            AvailabilityReads++;
            if (Reject)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                {
                    Content = new StringContent("{\"errors\":{\"code\":\"validation_error\",\"title\":\"Validation Error\"}}",
                        Encoding.UTF8, "application/json")
                });
            if (EmptyAvailability)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"meta\":{}}", Encoding.UTF8, "application/json")
                });
            return base.SendAsync(request, ct);
        }
    }
}
