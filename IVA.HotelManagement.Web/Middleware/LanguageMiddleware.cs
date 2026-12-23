using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Tenancy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace IVA.HotelManagement.Web.Middleware;

public class LanguageMiddleware
{
    private readonly RequestDelegate _next;
    private static readonly HashSet<string> SkipPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "/Admin", "/Account", "/Setup", "/api", "/lib", "/css", "/js", "/images", "/uploads", "/favicon"
    };

    // Çeviri/dil context'i kullanmayan, saf JSON/binary döndüren public API yolları.
    // Calendar sorunu için eklendi — bu path middleware'i tamamen atlıyor.
    private static readonly HashSet<string> SkipExactPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "/Room/Availability", "/panel-open"
    };

    // TR için prefix KULLANILMAZ — TR içerik prefix'siz URL'de serve edilir.
    // Sadece EN ve AR prefix'lidir (/en/..., /ar/...).
    // Eski /tr/... URL'leri 301 ile prefix'siz URL'e yönlendirilir.
    private const string TrLangCode = "tr";

    public LanguageMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "/";

        // 0) Platform host'u (süper-admin konsolu) tenant çözmez; çeviriler tenant-scoped
        // cache'e (TenantMemoryCache) dayanır ve tenant olmadan patlar. Platform host'unda
        // TR context + boş çeviri seti ile geç — konsol kendi kendine yeterlidir.
        var tenantRequest = context.RequestServices.GetService<TenantRequest>();
        if (tenantRequest?.IsPlatform == true)
        {
            context.Items["Lang"] = TrLangCode;
            context.Items["IsRtl"] = false;
            context.Items["LangNativeName"] = "Türkçe";
            context.Items["LangFlagIcon"] = "🇹🇷";
            context.Items["Translations"] = new Dictionary<string, string>();
            context.Items["ActiveLanguages"] = Array.Empty<object>();
            await _next(context);
            return;
        }

        // Binary media is language-independent: do not emit a language cookie (shared caches reject Set-Cookie).
        // Keep the calendar's pure JSON bypass as well.
        if (SkipExactPaths.Contains(path) || context.Request.Path.StartsWithSegments("/media", StringComparison.OrdinalIgnoreCase))
        {
            context.Items["Lang"] = TrLangCode;
            context.Items["IsRtl"] = false;
            await _next(context);
            return;
        }

        // 2) Admin, Account, static dosyalar → TR context ile devam
        if (SkipPrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            context.Items["Lang"] = TrLangCode;
            context.Items["IsRtl"] = false;
            context.Items["LangNativeName"] = "Türkçe";
            context.Items["LangFlagIcon"] = "🇹🇷";

            var trService = context.RequestServices.GetRequiredService<ITranslationService>();
            var lService = context.RequestServices.GetRequiredService<ILanguageService>();
            context.Items["Translations"] = await trService.GetTranslationsForLanguageAsync(TrLangCode);
            context.Items["ActiveLanguages"] = await lService.GetActiveLanguagesAsync();

            await _next(context);
            return;
        }

        var langService = context.RequestServices.GetRequiredService<ILanguageService>();
        var translationService = context.RequestServices.GetRequiredService<ITranslationService>();

        // 3) URL'den dil kodunu parse et
        var segments = path.TrimStart('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        string? detectedLangCode = null;
        string remainingPath = path;

        if (segments.Length > 0)
        {
            var firstSegment = segments[0].ToLower();

            if (firstSegment.Length >= 2 && firstSegment.Length <= 3)
            {
                var lang = await langService.GetLanguageByCodeAsync(firstSegment);
                if (lang != null && lang.IsActive)
                {
                    var siteRemainder = "/" + string.Join("/", segments.Skip(1));

                    // Dil global olarak açık ama bu otelin sitesinde kapalı (SiteLanguages): eski bağlantı TR sayfasına gider.
                    if (!lang.IsDefault && !(await langService.GetActiveLanguagesAsync())
                            .Any(l => l.Code.Equals(lang.Code, StringComparison.OrdinalIgnoreCase)))
                    {
                        if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
                        {
                            context.Response.Redirect(siteRemainder + context.Request.QueryString.Value);
                            return;
                        }
                        context.Response.StatusCode = StatusCodes.Status404NotFound;
                        return;
                    }

                    detectedLangCode = lang.Code;
                    remainingPath = siteRemainder;
                }
            }
        }

        if (detectedLangCode != null)
        {
            // URL'de dil kodu var

            // /tr/... → 301 redirect → prefix'siz URL (SEO: TR artık prefix kullanmıyor)
            if (detectedLangCode.Equals(TrLangCode, StringComparison.OrdinalIgnoreCase)
                && context.Request.Method == "GET")
            {
                var redirectTarget = remainingPath == "/" ? "/" : remainingPath;
                if (context.Request.QueryString.HasValue)
                    redirectTarget += context.Request.QueryString.Value;

                context.Response.Redirect(redirectTarget, permanent: true); // 301
                return;
            }

            // EN, AR vb. → normal işle
            var langObj = await langService.GetLanguageByCodeAsync(detectedLangCode);

            SetLanguageContext(context, langObj!.Code, langObj.IsRtl, langObj.NativeName, langObj.FlagIcon);
            SetLanguageCookie(context, langObj.Code);

            context.Items["Translations"] = await translationService.GetTranslationsForLanguageAsync(langObj.Code);
            context.Items["ActiveLanguages"] = await langService.GetActiveLanguagesAsync();

            context.Request.Path = remainingPath;

            await _next(context);
        }
        else
        {
            // URL'de dil kodu yok → TR olarak işle (prefix'siz URL = TR)

            if (context.Request.Method != "GET")
            {
                // POST da prefix'siz = TR. EN/AR formları T.Url ile /en, /ar önekine gönderir. Dil çerezi tarayıcıda
                // tektir ve son açılan sekmeyi gösterir; ondan okumak başka sekmede açılan AR'yi TR formuna taşıyordu.
                var lang = await langService.GetLanguageByCodeAsync(TrLangCode);
                SetLanguageContext(context, TrLangCode, false, lang?.NativeName ?? "Türkçe", lang?.FlagIcon ?? "🇹🇷");
                context.Items["Translations"] = await translationService.GetTranslationsForLanguageAsync(TrLangCode);
                context.Items["ActiveLanguages"] = await langService.GetActiveLanguagesAsync();
                await _next(context);
                return;
            }

            // GET: prefix'siz URL = TR, direkt işle (yönlendirme yok)
            var trLang = await langService.GetLanguageByCodeAsync(TrLangCode);

            SetLanguageContext(context, TrLangCode, false, trLang?.NativeName ?? "Türkçe", trLang?.FlagIcon ?? "🇹🇷");
            SetLanguageCookie(context, TrLangCode);

            context.Items["Translations"] = await translationService.GetTranslationsForLanguageAsync(TrLangCode);
            context.Items["ActiveLanguages"] = await langService.GetActiveLanguagesAsync();

            await _next(context);
        }
    }

    private static void SetLanguageContext(HttpContext context, string code, bool isRtl, string nativeName, string flagIcon)
    {
        context.Items["Lang"] = code;
        context.Items["IsRtl"] = isRtl;
        context.Items["LangNativeName"] = nativeName;
        context.Items["LangFlagIcon"] = flagIcon;
    }

    private static void SetLanguageCookie(HttpContext context, string langCode)
    {
        context.Response.Cookies.Append("lang", langCode, new CookieOptions
        {
            Expires = DateTimeOffset.UtcNow.AddDays(365),
            HttpOnly = false,
            SameSite = SameSiteMode.Lax,
            IsEssential = true
        });
    }
}
