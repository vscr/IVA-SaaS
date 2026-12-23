using System.Security.Claims;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Web.Infrastructure;

public sealed record ChannelSupportAudit(Guid TenantId, string Actor, string Operation, DateTime StartedAt,
    DateTime? FinishedAt, string Status);

/// <summary>Runs after PlatformOwner/MFA and antiforgery. Tenant is always taken from the URL.</summary>
public sealed class ChannelSupportAuditFilter(IServiceScopeFactory scopes) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var path = context.HttpContext.Request.Path.Value ?? "";
        if (!path.Contains("/Channex", StringComparison.OrdinalIgnoreCase)) { await next(); return; }
        var route = context.RouteData.Values;
        if (!Guid.TryParse((route.GetValueOrDefault("tenantId") ?? route.GetValueOrDefault("id"))?.ToString(), out var tenantId))
        { context.Result = new NotFoundResult(); return; }
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<ApplicationDbContext>();
        if (!await db.Tenants.AnyAsync(t => t.Id == tenantId, context.HttpContext.RequestAborted))
        { context.Result = new NotFoundResult(); return; }
        await services.GetRequiredService<TenantAccessService>().InitializePlatformAsync(tenantId, context.HttpContext.RequestAborted);
        context.ActionDescriptor.RouteValues.TryGetValue("action", out var operation);
        operation ??= "";
        if (!await OwnsSelectionAsync(db, services.GetRequiredService<ChannexSyncService>(), operation,
                context.ActionArguments, context.HttpContext.RequestAborted))
        { context.Result = new NotFoundResult(); return; }
        if (!HttpMethods.IsPost(context.HttpContext.Request.Method)) { await next(); return; }

        var store = services.GetRequiredService<TenantIntegrationStore>();
        var section = "ChannelAudit:" + Guid.NewGuid().ToString("N");
        var audit = new ChannelSupportAudit(tenantId, context.HttpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "",
            operation, DateTime.UtcNow, null, "Başladı");
        await store.SaveAsync(section, audit, context.HttpContext.RequestAborted);
        try
        {
            var result = await next();
            await store.SaveAsync(section, audit with { FinishedAt = DateTime.UtcNow,
                Status = result.Exception == null ? "Yanıtlandı" : "Sonuç belirsiz" }, CancellationToken.None);
        }
        catch
        {
            await store.SaveAsync(section, audit with { FinishedAt = DateTime.UtcNow, Status = "Sonuç belirsiz" }, CancellationToken.None);
            throw;
        }
    }

    private static async Task<bool> OwnsSelectionAsync(ApplicationDbContext db, ChannexSyncService sync, string operation,
        IDictionary<string, object?> args, CancellationToken ct)
    {
        int Id(string key) => args.TryGetValue(key, out var value) && value is int id ? id : 0;
        var selectedId = Id("id"); var roomId = Id("roomId"); var memberId = Id("memberId");
        var baseUrl = ChannexStagingClient.BaseUrlFor(sync.Options.Environment);
        var types = db.ChannelRoomTypes.Where(t => t.ChannelPropertyMapping.ChannelConnection.ProviderCode == ChannexStagingMappingService.ProviderCode
            && t.ChannelPropertyMapping.ChannelConnection.ApiBaseUrl == baseUrl
            && t.ChannelPropertyMapping.ExternalPropertyId == sync.Options.PropertyId);
        var typeId = operation switch {
            "MigrateLegacyRatePlan" or "SetMealType" => Id("roomTypeId"),
            "AddRoomTypeMember" or "SaveRestriction" or "DeleteRestriction" => Id("typeId"),
            "RenameRoomType" or "DeleteRoomType" or "RepairRoomType" or "BindPendingRoomType" => Id("id"), _ => 0 };
        if (operation is "MigrateLegacyRatePlan" or "SetMealType" or "AddRoomTypeMember" or "SaveRestriction" or "DeleteRestriction"
            or "RenameRoomType" or "DeleteRoomType" or "RepairRoomType" or "BindPendingRoomType")
            if (typeId <= 0 || !await types.AnyAsync(t => t.Id == typeId, ct)) return false;
        if (operation is "SaveRestriction" or "DeleteRestriction" && Id("id") != 0
            && !await db.ChannelStayRestrictions.AnyAsync(r => r.Id == selectedId && r.ChannelRoomTypeId == typeId, ct)) return false;
        if (operation == "AddRoomTypeMember" && !await db.Rooms.AnyAsync(r => r.Id == roomId, ct)) return false;
        if (operation == "RemoveRoomTypeMember" && !await db.ChannelRoomTypeMembers
            .AnyAsync(m => m.Id == memberId && types.Any(t => t.Id == m.ChannelRoomTypeId), ct)) return false;
        var connections = db.ChannelConnections.Where(c => c.ProviderCode == ChannexStagingMappingService.ProviderCode
            && c.ApiBaseUrl == baseUrl && c.Properties.Any(p => p.ExternalPropertyId == sync.Options.PropertyId));
        if (operation is "Retry" or "Revision")
            return await db.ChannelBookingRevisions.AnyAsync(r => r.Id == selectedId && connections.Any(c => c.Id == r.ChannelConnectionId), ct);
        if (operation == "Job")
            return await db.ChannelSyncOutbox.AnyAsync(j => j.Id == selectedId && connections.Any(c => c.Id == j.ChannelConnectionId), ct);
        if (operation == "ResolveIssue")
            return await db.ChannelSyncIssues.AnyAsync(i => i.Id == selectedId && connections.Any(c => c.Id == i.ChannelConnectionId), ct);
        return true;
    }
}
