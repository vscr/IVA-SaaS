using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Web.Controllers.Admin;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Defne, 7 Kasım 2026 18:03 UTC: Channex staging geç yanıt verdi, /Admin/Channex/Run genel hata sayfası gösterdi
// (unhandled TaskCanceledException). Zaman aşımı artık panel uyarısıdır; kuyruk kaybolmaz, sonraki döngü gönderir.
public sealed partial class ChannexEnvironmentTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public Task ManualRunTimeoutShowsAWarningAndKeepsTheQueue() => WithPostgresAsync(async (provider, handler, _) =>
    {
        await R1A06SeedAsync(provider);
        var remote = new R1A06Remote(provider, handler);
        var respond = handler.BeforeResponse!;
        var timeOut = false;
        handler.BeforeResponse = (request, ct) => timeOut && request.Method == HttpMethod.Post
            && request.RequestUri!.AbsolutePath.EndsWith("/availability", StringComparison.Ordinal)
                ? throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout", new TimeoutException())
                : respond(request, ct);
        await using var manual = await TenantScopeAsync(provider);
        var controller = Controller(manual.ServiceProvider);
        var db = manual.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await controller.Run(default); // receive + plan
        foreach (var job in await db.ChannelSyncOutbox.ToListAsync()) job.AvailableAt = DateTime.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();

        controller.TempData.Clear();
        timeOut = true;
        var page = Assert.IsType<RedirectToActionResult>(await controller.Run(default));

        Assert.Equal(nameof(ChannexController.Index), page.ActionName);
        Assert.Equal(ChannexController.TimeoutMessage, controller.TempData["ChannexWarning"]);
        Assert.Null(controller.TempData["ChannexError"]);
        Assert.Null(controller.TempData["ChannexMessage"]);
        db.ChangeTracker.Clear();
        var queued = await db.ChannelSyncOutbox.AsNoTracking().Where(j => j.AggregateType != "ari_change").ToListAsync();
        Assert.Contains(queued, j => j.Operation == ChannelSyncOperation.Availability);
        Assert.All(queued, j => Assert.NotEqual(ChannelSyncStatus.Completed, j.Status)); // kuyrukta, kaybolmadı

        // Aynı zaman aşımı otel sahibinin yüzeyinde (denetleyici filtresinden geçen istek): sade cümle, teknik ayrıntı yok.
        var ownerSurface = Controller(manual.ServiceProvider);
        await ChannexOwnerNoticeTests.RunOwnerFilterAsync(ownerSurface, nameof(ChannexController.Index));
        ownerSurface.TempData.Clear();
        Assert.IsType<RedirectToActionResult>(await ownerSurface.Run(default));
        Assert.Equal(ChannexController.OwnerTimeoutMessage, ownerSurface.TempData["ChannexWarning"]);
        Assert.Null(ownerSurface.TempData["ChannexError"]);
        db.ChangeTracker.Clear();

        // Channex yeniden yanıt verince aynı işler gönderilir ve geri okunur.
        timeOut = false;
        controller.TempData.Clear();
        await controller.Run(default);
        Assert.Null(controller.TempData["ChannexError"]);
        Assert.Null(controller.TempData["ChannexWarning"]);
        db.ChangeTracker.Clear();
        Assert.All(await db.ChannelSyncOutbox.AsNoTracking().ToListAsync(), j => Assert.Equal(ChannelSyncStatus.Completed, j.Status));
        Assert.True(remote.Acked);
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task AbortedRequestIsNotReportedAsAChannexTimeout() => WithPostgresAsync(async (provider, handler, _) =>
    {
        await R1A06SeedAsync(provider);
        using var aborted = new CancellationTokenSource();
        handler.BeforeResponse = (_, _) =>
        {
            aborted.Cancel(); // kullanıcı sayfadan ayrıldı (RequestAborted)
            throw new TaskCanceledException("client went away");
        };
        await using var manual = await TenantScopeAsync(provider);
        var controller = Controller(manual.ServiceProvider);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => controller.Run(aborted.Token));
        Assert.Null(controller.TempData["ChannexWarning"]);
        Assert.Null(controller.TempData["ChannexError"]);
    });
}
