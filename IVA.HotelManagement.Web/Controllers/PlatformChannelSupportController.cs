using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Controllers.Admin;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Web.Controllers;

[Authorize, PlatformOwner]
[ServiceFilter(typeof(ChannelSupportAuditFilter))]
[Route("Platform/{tenantId:guid}/Channex")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PlatformChannelSupportController(IServiceScopeFactory scopes) : Controller
{
    private async Task<IActionResult> RunAsync(Guid tenantId, Func<ChannexController, Task<IActionResult>> action,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializePlatformAsync(tenantId, ct);
        var inner = ActivatorUtilities.CreateInstance<ChannexController>(scope.ServiceProvider);
        inner.ControllerContext = new ControllerContext(ControllerContext);
        inner.TempData = TempData;
        var result = await action(inner);
        if (result is RedirectToActionResult redirect)
        {
            var section = ControllerContext.ActionDescriptor.ActionName switch {
                nameof(Doctor) => "support-doctor",
                nameof(Retry) or nameof(Recover) or nameof(ResolveIssue) => "support-feed",
                _ => "support-maintenance"
            };
            return LocalRedirect($"/Platform/{tenantId}/Channex" + (redirect.ActionName == nameof(ChannexController.RoomTypes) ? "/RoomTypes" : "#" + section));
        }
        if (result is ViewResult view)
        {
            view.ViewData!["ChannelSupportRoot"] = $"/Platform/{tenantId}/Channex";
            view.ViewData["Title"] = "Kanal desteği";
            view.ViewData["PlatformNav"] = "hotels";
        }
        return result;
    }

    [HttpGet("RoomTypes")]
    public Task<IActionResult> RoomTypes([FromRoute] Guid tenantId, CancellationToken ct) => RunAsync(tenantId, c => c.RoomTypes(ct), ct);
    [HttpGet("Revision/{id:int}")]
    public Task<IActionResult> Revision([FromRoute] Guid tenantId, [FromRoute] int id, CancellationToken ct) => RunAsync(tenantId, c => c.Revision(id, ct), ct);
    [HttpGet("Job/{id:int}")]
    public async Task<IActionResult> Job([FromRoute] Guid tenantId, [FromRoute] int id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializePlatformAsync(tenantId, ct);
        var job = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().ChannelSyncOutbox.AsNoTracking().SingleAsync(j => j.Id == id, ct);
        ViewData["ChannelSupportRoot"] = $"/Platform/{tenantId}/Channex";
        return View("~/Views/Platform/ChannelJob.cshtml", job);
    }

    [HttpPost("ContentSync"), ValidateAntiForgeryToken]
    public Task<IActionResult> ContentSync([FromRoute] Guid tenantId, CancellationToken ct) =>
        RunAsync(tenantId, c => c.ContentSync(ct), ct);

    [HttpPost("MigrateLegacyRatePlan"), ValidateAntiForgeryToken]
    public Task<IActionResult> MigrateLegacyRatePlan([FromRoute] Guid tenantId, int roomTypeId, CancellationToken ct) =>
        RunAsync(tenantId, c => c.MigrateLegacyRatePlan(roomTypeId, ct), ct);

    [HttpPost("SetMealType"), ValidateAntiForgeryToken]
    public Task<IActionResult> SetMealType([FromRoute] Guid tenantId, int roomTypeId, CancellationToken ct) =>
        RunAsync(tenantId, c => c.SetMealType(roomTypeId, ct), ct);

    [HttpPost("QueueFull"), ValidateAntiForgeryToken]
    public Task<IActionResult> QueueFull([FromRoute] Guid tenantId, CancellationToken ct) =>
        RunAsync(tenantId, c => c.QueueFull(ct), ct);

    [HttpPost("Run"), ValidateAntiForgeryToken]
    public Task<IActionResult> Run([FromRoute] Guid tenantId, CancellationToken ct) =>
        RunAsync(tenantId, c => c.Run(ct), ct);

    [HttpPost("Doctor"), ValidateAntiForgeryToken]
    public Task<IActionResult> Doctor([FromRoute] Guid tenantId, CancellationToken ct) =>
        RunAsync(tenantId, c => c.Doctor(ct), ct);

    [HttpPost("Recover"), ValidateAntiForgeryToken]
    public Task<IActionResult> Recover([FromRoute] Guid tenantId, DateTimeOffset? outageStart, DateTime? since, CancellationToken ct) =>
        RunAsync(tenantId, c => c.Recover(outageStart, ct, since), ct);

    [HttpPost("Retry"), ValidateAntiForgeryToken]
    public Task<IActionResult> Retry([FromRoute] Guid tenantId, int id, CancellationToken ct) =>
        RunAsync(tenantId, c => c.Retry(id, ct), ct);

    [HttpPost("ResolveIssue"), ValidateAntiForgeryToken]
    public Task<IActionResult> ResolveIssue([FromRoute] Guid tenantId, int id, CancellationToken ct) =>
        RunAsync(tenantId, c => c.ResolveIssue(id, ct), ct);

    [HttpPost("RoomTypes/Initialize"), ValidateAntiForgeryToken]
    public Task<IActionResult> InitializeRoomTypes([FromRoute] Guid tenantId, CancellationToken ct) =>
        RunAsync(tenantId, c => c.InitializeRoomTypes(ct), ct);

    [HttpPost("RoomTypes/Create"), ValidateAntiForgeryToken]
    public Task<IActionResult> CreateRoomType([FromRoute] Guid tenantId, string title, CancellationToken ct) =>
        RunAsync(tenantId, c => c.CreateRoomType(title, ct), ct);

    [HttpPost("RoomTypes/Rename"), ValidateAntiForgeryToken]
    public Task<IActionResult> RenameRoomType([FromRoute] Guid tenantId, int id, string title, CancellationToken ct) =>
        RunAsync(tenantId, c => c.RenameRoomType(id, title, ct), ct);

    [HttpPost("RoomTypes/AddMember"), ValidateAntiForgeryToken]
    public Task<IActionResult> AddRoomTypeMember([FromRoute] Guid tenantId, int typeId, int roomId, CancellationToken ct) =>
        RunAsync(tenantId, c => c.AddRoomTypeMember(typeId, roomId, ct), ct);

    [HttpPost("RoomTypes/RemoveMember"), ValidateAntiForgeryToken]
    public Task<IActionResult> RemoveRoomTypeMember([FromRoute] Guid tenantId, int memberId, CancellationToken ct) =>
        RunAsync(tenantId, c => c.RemoveRoomTypeMember(memberId, ct), ct);

    [HttpPost("RoomTypes/Delete"), ValidateAntiForgeryToken]
    public Task<IActionResult> DeleteRoomType([FromRoute] Guid tenantId, int id, CancellationToken ct) =>
        RunAsync(tenantId, c => c.DeleteRoomType(id, ct), ct);

    [HttpPost("RoomTypes/Repair"), ValidateAntiForgeryToken]
    public Task<IActionResult> RepairRoomType([FromRoute] Guid tenantId, int id, CancellationToken ct) =>
        RunAsync(tenantId, c => c.RepairRoomType(id, ct), ct);

    [HttpPost("RoomTypes/BindPending"), ValidateAntiForgeryToken]
    public Task<IActionResult> BindPendingRoomType([FromRoute] Guid tenantId, int id, string? remoteRoomTypeId, string? remoteRatePlanId, CancellationToken ct) =>
        RunAsync(tenantId, c => c.BindPendingRoomType(id, remoteRoomTypeId, remoteRatePlanId, ct), ct);

    [HttpPost("RoomTypes/SaveRestriction"), ValidateAntiForgeryToken]
    public Task<IActionResult> SaveRestriction([FromRoute] Guid tenantId, int typeId, int id, DateOnly startDate, DateOnly endDate, int minStayArrival, bool closedToArrival, bool closedToDeparture, CancellationToken ct) =>
        RunAsync(tenantId, c => c.SaveRestriction(typeId, id, startDate, endDate, minStayArrival, closedToArrival, closedToDeparture, ct), ct);

    [HttpPost("RoomTypes/DeleteRestriction"), ValidateAntiForgeryToken]
    public Task<IActionResult> DeleteRestriction([FromRoute] Guid tenantId, int typeId, int id, CancellationToken ct) =>
        RunAsync(tenantId, c => c.DeleteRestriction(typeId, id, ct), ct);
}
