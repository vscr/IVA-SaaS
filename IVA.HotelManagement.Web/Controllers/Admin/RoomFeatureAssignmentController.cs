using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

[Authorize(Roles = "Admin,Manager")]
[Route("Admin/[controller]")]
public class RoomFeatureAssignmentController : Controller
{
    private readonly IRoomFeatureAssignmentService _assignment;
    private readonly IRoomService _roomService;

    public RoomFeatureAssignmentController(
        IRoomFeatureAssignmentService assignment,
        IRoomService roomService)
    {
        _assignment = assignment;
        _roomService = roomService;
    }

    // GET /Admin/RoomFeatureAssignment/Manage/1
    [HttpGet("Manage/{roomId:int}")]
    public async Task<IActionResult> Manage(int roomId)
    {
        ViewData["ActiveMenu"] = "Rooms";
        var room = await _roomService.GetByIdAsync(roomId);
        if (room is null) return NotFound();

        ViewBag.Room = room;
        ViewBag.RoomId = roomId;

        var amenities = await _assignment.GetRoomAssignmentsAsync(roomId, FeatureKind.Amenity);
        var features = await _assignment.GetRoomAssignmentsAsync(roomId, FeatureKind.Feature);
        var availableAmenities = await _assignment.GetAvailableFeaturesAsync(roomId, FeatureKind.Amenity);
        var availableFeatures = await _assignment.GetAvailableFeaturesAsync(roomId, FeatureKind.Feature);

        ViewBag.Amenities = amenities;
        ViewBag.Features = features;
        ViewBag.AvailableAmenities = availableAmenities;
        ViewBag.AvailableFeatures = availableFeatures;

        return View("~/Views/Admin/RoomFeatureAssignment/Manage.cshtml");
    }

    // POST /Admin/RoomFeatureAssignment/Assign
    // Atama/kaldırma/adet formları tam sayfa gönderilir: sonuç kısa bildirim (toast) olur ve sayfaya dönülür.
    // Kanal eşitlemesi işlemi durdurursa sahip ham JSON yerine sade cümle görür (ChannelProblemNotice).
    [HttpPost("Assign")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Assign(int roomId, int featureId, int quantity = 1)
    {
        try { await _assignment.AssignAsync(roomId, featureId, quantity); }
        catch (ChannexStagingException ex) { return BackWithError(roomId, ex); }
        TempData["Success"] = "Özellik odaya eklendi.";
        return RedirectToAction("Manage", new { roomId });
    }

    // POST /Admin/RoomFeatureAssignment/Unassign
    [HttpPost("Unassign")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Unassign(int roomFeatureId, int roomId)
    {
        try { await _assignment.UnassignAsync(roomFeatureId); }
        catch (ChannexStagingException ex) { return BackWithError(roomId, ex); }
        TempData["Success"] = "Özellik odadan kaldırıldı.";
        return RedirectToAction("Manage", new { roomId });
    }

    // POST /Admin/RoomFeatureAssignment/UpdateQuantity
    [HttpPost("UpdateQuantity")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateQuantity(int roomFeatureId, int roomId, int quantity)
    {
        try { await _assignment.UpdateQuantityAsync(roomFeatureId, quantity); }
        catch (ChannexStagingException ex) { return BackWithError(roomId, ex); }
        TempData["Success"] = "Özellik adedi güncellendi.";
        return RedirectToAction("Manage", new { roomId });
    }

    // POST /Admin/RoomFeatureAssignment/Reorder (AJAX: sürükle-bırak sıralaması)
    [HttpPost("Reorder")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Reorder([FromBody] List<int> orderedIds)
    {
        try { await _assignment.ReorderAsync(orderedIds); }
        catch (ChannexStagingException ex) { return Conflict(new { error = this.ChannelProblem(ex) }); }
        return Ok();
    }

    private RedirectToActionResult BackWithError(int roomId, ChannexStagingException ex)
    {
        TempData["ErrorMessage"] = this.ChannelProblem(ex);
        return RedirectToAction("Manage", new { roomId });
    }
}
