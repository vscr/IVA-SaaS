using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace IVA.HotelManagement.Web.Filters;

// Otel paneli kayıt dönüşü (13.11.2026): kayıt hangi bölümden yapıldıysa sayfa o bölüme döner.
// Panel formları (wwwroot/js/admin-flash.js) bulundukları bölümün kimliğini gizli "_section" alanıyla gönderir. Eylem
// aynı sayfaya yönlendirirse bu filtre adrese #bölüm parçası ekler: JavaScript'siz tam yüklemede de sayfa o bölüme iner.
// Sonuç mesajının kendisi yalnız kısa bildirimdir (toast, Views/Shared/_Toasts.cshtml); bölüme mesaj yazılmaz.
public sealed partial class AdminFlashSectionFilter : IResultFilter
{
    public const string FormField = "_section";

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_-]{0,63}$")]
    private static partial Regex SectionPattern();

    public static bool IsValidSection(string? section) => !string.IsNullOrEmpty(section) && SectionPattern().IsMatch(section);

    public void OnResultExecuting(ResultExecutingContext context)
    {
        var request = context.HttpContext.Request;
        if (!HttpMethods.IsPost(request.Method) || !request.HasFormContentType) return;
        if (!request.Path.StartsWithSegments("/Admin", StringComparison.OrdinalIgnoreCase)) return;
        var section = request.Form[FormField].ToString();
        if (!IsValidSection(section)) return;

        // Eylemin kendi parçası (#satır, #paymentLedger …) varsa korunur.
        switch (context.Result)
        {
            case RedirectToActionResult action:
                action.Fragment ??= section;
                break;
            case RedirectResult redirect when IsLocal(redirect.Url, request):
                if (!redirect.Url.Contains('#'))
                    context.Result = new RedirectResult(redirect.Url + "#" + section, redirect.Permanent, redirect.PreserveMethod);
                break;
            case LocalRedirectResult local:
                if (!local.Url.Contains('#'))
                    context.Result = new LocalRedirectResult(local.Url + "#" + section, local.Permanent, local.PreserveMethod);
                break;
        }
    }

    public void OnResultExecuted(ResultExecutedContext context) { }

    // Yalnız uygulama içi adres ("/..." ama "//" ya da "/\" değil) ve aynı sunucuya dönen Referer.
    private static bool IsLocal(string url, HttpRequest request)
    {
        if (url.StartsWith('/')) return url.Length == 1 || (url[1] != '/' && url[1] != '\\');
        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && string.Equals(uri.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }
}
