using IVA.HotelManagement.Infrastructure.Data;

namespace IVA.HotelManagement.Web.Infrastructure;

/// <summary>Rezervasyon geçmişine web isteğindeki işlemi yapanı taşır.</summary>
public sealed class ChangeActorMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var actor = context.User.Identity?.IsAuthenticated == true
            ? context.User.Identity.Name ?? ChangeActor.System
            : context.Request.Path.StartsWithSegments("/Agency", StringComparison.OrdinalIgnoreCase)
                ? "Acente"
                : context.Request.Path.StartsWithSegments("/api/channex", StringComparison.OrdinalIgnoreCase)
                    ? "Channex" : ChangeActor.Guest;
        using (ChangeActor.Begin(actor)) await next(context);
    }
}
