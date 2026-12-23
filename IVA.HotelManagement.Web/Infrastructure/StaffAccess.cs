using System.Security.Claims;
using IVA.HotelManagement.Core.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace IVA.HotelManagement.Web.Infrastructure;

/// <summary>
/// Least privilege for the tenant "Staff" (front desk) membership role. Staff never receives the Admin role: it may
/// only run admin actions explicitly marked <see cref="StaffAllowedAttribute"/> on controllers that admit the Staff
/// role and carry <see cref="StaffLeastPrivilegeAttribute"/>, and only within the fixed permission set below
/// (dashboard, calendar and reservation viewing, check-in/check-out). Settings, rooms, prices, finance, users,
/// integrations, creating/editing/cancelling/deleting bookings and payments stay Admin/Manager. Widening this is a
/// per-tenant permission screen (deferred), not a role change.
/// </summary>
public static class StaffAccess
{
    public const string Role = "Staff";

    /// <summary>Status-only change (check-in/check-out); Managers pass the same actions with reservations.edit.</summary>
    public const string ReservationStatusPermission = "reservations.status";

    public static readonly IReadOnlySet<string> Permissions = new HashSet<string>(StringComparer.Ordinal)
    {
        "dashboard.view", "calendar.view", "reservations.view", ReservationStatusPermission
    };

    /// <summary>The only target statuses Staff may ask for (quick request check). The source status is checked by the
    /// reservation service on the current record: see <see cref="ReservationStatusTransitions.IsAllowedForFrontDesk"/>.</summary>
    public static readonly IReadOnlySet<ReservationStatus> Statuses =
        new HashSet<ReservationStatus> { ReservationStatus.CheckedIn, ReservationStatus.CheckedOut };

    /// <summary>A Staff principal without Admin/Manager (tenant mode projects exactly one role per request).</summary>
    public static bool IsStaffOnly(ClaimsPrincipal user) =>
        user.Identity?.IsAuthenticated == true && user.IsInRole(Role) && !user.IsInRole("Admin") && !user.IsInRole("Manager");

    /// <summary>The actor the reservation service enforces its transition rules for.</summary>
    public static ReservationStatusActor Actor(ClaimsPrincipal user) =>
        IsStaffOnly(user) ? ReservationStatusActor.FrontDesk : ReservationStatusActor.Management;
}

/// <summary>Marks an admin action a Staff-only principal may run (subject to the action's permission check).</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class StaffAllowedAttribute : Attribute;

/// <summary>On a controller that admits the Staff role: every action not marked <see cref="StaffAllowedAttribute"/>
/// is denied to Staff, so new actions stay closed to Staff by default.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class StaffLeastPrivilegeAttribute : Attribute, IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        if (!StaffAccess.IsStaffOnly(context.HttpContext.User)) return;
        if (context.ActionDescriptor.EndpointMetadata.OfType<StaffAllowedAttribute>().Any()) return;
        context.Result = new RedirectResult(PanelAuthPaths.AccessDenied);
    }
}
