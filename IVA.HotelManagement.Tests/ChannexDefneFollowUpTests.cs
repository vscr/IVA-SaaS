using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Web.Controllers.Admin;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Defne Channex testleri (7 Kasım 2026) sonrası dört düzeltme: ad çakışmasında içerik senkronu mesajı (G3), eksik tipin adıyla
// söylenmesi, kurulum durumunun worker'da Error yerine seyreltilmiş Warning olması ve panel işlemlerinde Channex zaman aşımı.
public sealed partial class ChannexIntegrationTests
{
    private const string DeletedRoomTypeId = "88888888-8888-4888-8888-888888888888";
    private const string DeletedRateId = "99999999-9999-4999-8999-999999999999";

    // ---------- 2) G3: uzak tip silinmiş + aynı adlı elle açılmış tip ----------
    [Fact]
    public async Task ContentSyncReportsDeletedTypeAndForeignTitleTogetherBeforeAnyWrite()
    {
        await using var db = await DatabaseAsync();
        var handler = new ForeignTitleHandler(" room 101 ", includeOwned: false);
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));

        var error = await Assert.ThrowsAsync<ChannexStagingException>(() => service.SyncContentAsync(default));

        // Yeniden oluştur'un verdiği çakışma metni, silinmiş kayıt bilgisiyle birlikte (eski otomatik başlık "101 - " öneki senkronda atılır).
        Assert.StartsWith("101 Room 101: kayıtlı Channex oda tipi silinmiş. Channex'te \"Room 101\" adlı bir oda tipi zaten var ve IVA'ya ait değil", error.Message);
        Assert.Contains("silin ya da yeniden adlandırın", error.Message);
        Assert.Equal(0, handler.Writes);
        db.ChangeTracker.Clear();
        Assert.Equal(RoomTypeId, (await db.ChannelRoomTypes.SingleAsync()).ExternalRoomTypeId);
    }

    [Fact]
    public async Task ContentSyncStopsOnADeletedTypeBeforeAnyWriteWhenTheTitleIsFree()
    {
        await using var db = await DatabaseAsync();
        var handler = new ForeignTitleHandler(null, includeOwned: false);
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));

        var error = await Assert.ThrowsAsync<ChannexStagingException>(() => service.SyncContentAsync(default));

        Assert.Equal("101 Room 101: kayıtlı Channex oda tipi silinmiş. Oda Tipleri ekranından 'Yeniden oluştur' işlemini çalıştırın.", error.Message);
        Assert.Equal(0, handler.Writes);
    }

    // ---------- 3) eksik tip adıyla ve yapılacak işle ----------
    [Fact]
    public async Task PlanNamesTheMissingRoomTypeAndWhatToDo()
    {
        await using var db = await DatabaseAsync();
        var handler = new ForeignTitleHandler(null, includeOwned: false);
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));

        var error = await Assert.ThrowsAsync<ChannexStagingException>(async () => await service.PlanAsync(await service.ConnectionAsync(default), true, default));

        Assert.Equal("Channex oda/fiyat yapısı IVA ile uyuşmuyor; fiyat/stok gönderilmedi. 101 - Room 101: Channex'te bu oda tipi yok (silinmiş olabilir); " +
            "Oda Tipleri ekranından 'Yeniden oluştur' çalıştırın.", error.Message);
        Assert.False(error.IsSetupIncomplete);
        Assert.Empty(await db.ChannelSyncOutbox.ToListAsync());
    }

    // Codex 19:48: iki uzak tip silinmişken yalnız biri onarıldı; sonuç ve hâlâ eksik olan tip birlikte söylenir.
    [Fact]
    public async Task RepairSaysWhatWasRebuiltAndWhichTypeIsStillMissing()
    {
        await using var db = await DatabaseAsync();
        db.Rooms.Add(new Room { Id = 2, Name = "Room 102", RoomCode = "102", Capacity = 2, BasePrice = 100 });
        var mapping = await db.ChannelPropertyMappings.SingleAsync();
        db.ChannelRoomTypes.Add(new ChannelRoomType
        {
            ChannelPropertyMappingId = mapping.Id, Code = "V102", Title = "Jakuzili Bungalov Çınar", ExternalRoomTypeId = DeletedRoomTypeId,
            ExternalRatePlanId = DeletedRateId, RatePlanDisplayName = "IVA STANDARD V102",
            Members = [new ChannelRoomTypeMember { RoomId = 2, IsActive = true }]
        });
        var first = await db.ChannelRoomTypes.SingleAsync(t => t.Code == "101");
        first.ExternalRatePlanId = OldRateId;
        await db.SaveChangesAsync();
        var handler = new RepairHandler(roomExists: false, planExists: false);
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));

        var error = await Assert.ThrowsAsync<ChannexStagingException>(() => service.RepairContentAsync(mapping.Id, first.Id, default));

        Assert.StartsWith("101 Room 101 Channex'te yeniden oluşturuldu ve geri okuma doğrulandı; tam fiyat/stok gönderimi ise kuyruğa alınamadı: ", error.Message);
        Assert.Contains("V102 Jakuzili Bungalov Çınar: Channex'te bu oda tipi yok (silinmiş olabilir); Oda Tipleri ekranından 'Yeniden oluştur' çalıştırın.", error.Message);
        Assert.Equal((1, 1), (handler.RoomCreates, handler.PlanCreates));
        db.ChangeTracker.Clear();
        var repaired = await db.ChannelRoomTypes.SingleAsync(t => t.Code == "101");
        Assert.Equal((NewRoomTypeId, NewRateId), (repaired.ExternalRoomTypeId, repaired.ExternalRatePlanId));
        Assert.False(repaired.RoomTypeCreatePending || repaired.RatePlanCreatePending);
    }

    // ---------- 4) kurulum durumu: hata değil, işaretli ve adlarıyla ----------
    [Fact]
    public async Task UnmappedSetupIsMarkedAsSetupIncompleteAndNamesTheTypes()
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.SingleAsync();
        type.ExternalRoomTypeId = null;
        type.ExternalRatePlanId = null;
        await db.SaveChangesAsync();
        var handler = new ForeignTitleHandler(null, includeOwned: false);
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));

        var error = await Assert.ThrowsAsync<ChannexStagingException>(async () => await service.PlanAsync(await service.ConnectionAsync(default), true, default));

        Assert.True(error.IsSetupIncomplete);
        Assert.Equal("Hiçbir oda tipi Channex ile eşleştirilmemiş (101 - Room 101). Önce içerik senkronizasyonu yapın.", error.Message);
        Assert.False(new ChannexStagingException("Channex HTTP 500 (api_error).", httpStatus: 500, code: "api_error").IsSetupIncomplete);
    }

    [Fact]
    public void SetupNoticeIsLoggedOnChangeThenHourly()
    {
        var throttle = new ChannexSetupNoticeThrottle(TimeSpan.FromHours(1));
        var defne = Guid.NewGuid();
        var other = Guid.NewGuid();
        var start = new DateTime(2026, 11, 7, 14, 40, 0, DateTimeKind.Utc);
        const string waiting = "Hiçbir oda tipi Channex ile eşleştirilmemiş (V101 Kılıç). Önce içerik senkronizasyonu yapın.";

        Assert.True(throttle.ShouldLog(defne, waiting, start));
        // Her dakikalık döngü: bir saat boyunca tekrar yazılmaz.
        for (var minute = 1; minute < 60; minute++)
            Assert.False(throttle.ShouldLog(defne, waiting, start.AddMinutes(minute)));
        Assert.True(throttle.ShouldLog(other, waiting, start.AddMinutes(5)));      // otel başına
        Assert.True(throttle.ShouldLog(defne, waiting, start.AddMinutes(60)));      // saatte bir
        Assert.True(throttle.ShouldLog(defne, "Hiçbir oda tipi tanımlı değil.", start.AddMinutes(61))); // durum değişti
        throttle.Clear(defne);                                                       // başarılı döngü
        Assert.True(throttle.ShouldLog(defne, "Hiçbir oda tipi tanımlı değil.", start.AddMinutes(62)));
    }

    // ---------- 1) zaman aşımı ile kullanıcı iptali ayrılır ----------
    [Fact]
    public void ControllerTreatsOnlyAnUncancelledRequestAsAChannexTimeout()
    {
        using var aborted = new CancellationTokenSource();
        aborted.Cancel();
        var timeout = new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout", new TimeoutException());

        Assert.True(ChannexController.IsRemoteTimeout(timeout, CancellationToken.None));
        Assert.True(ChannexController.IsRemoteTimeout(new OperationCanceledException(), CancellationToken.None));
        Assert.False(ChannexController.IsRemoteTimeout(timeout, aborted.Token));               // kullanıcı isteği bıraktı
        Assert.False(ChannexController.IsRemoteTimeout(new ChannexStagingException("x"), CancellationToken.None));
        Assert.False(ChannexController.IsRemoteTimeout(new HttpRequestException("x"), CancellationToken.None));
        Assert.DoesNotContain("api", ChannexController.TimeoutMessage, StringComparison.OrdinalIgnoreCase);
    }
}
