using IVA.HotelManagement.Core.Helpers;

namespace IVA.HotelManagement.Web.Infrastructure;

// CMS sayfaları kök adreste yayınlanır (/hakkimizda). Bu rota varsayılan "{controller}/{action}/{id?}"
// rotasıyla aynı uzunlukta olduğu için kısıtsız hali /Room gibi adreslerde belirsiz eşleşme doğururdu.
// Kısıt rezerve adları (controller adları dahil) reddeder; /Room varsayılan rotaya, /hakkimizda sayfaya düşer.
public sealed class PageSlugRouteConstraint : IRouteConstraint
{
    public const string Name = "pageSlug";

    public bool Match(HttpContext? httpContext, IRouter? route, string routeKey,
        RouteValueDictionary values, RouteDirection routeDirection) =>
        values.TryGetValue(routeKey, out var value) && value is not null && PageSlug.IsValid(Convert.ToString(value));

    /// <summary>Bu derlemedeki bütün controller adlarını sayfa adresi olarak kullanılamaz yapar.</summary>
    public static void ReserveControllerNames()
    {
        var names = typeof(PageSlugRouteConstraint).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(Microsoft.AspNetCore.Mvc.ControllerBase).IsAssignableFrom(t)
                && t.Name.EndsWith("Controller", StringComparison.Ordinal))
            .Select(t => t.Name[..^"Controller".Length]);
        PageSlug.RegisterReserved(names);
    }
}
