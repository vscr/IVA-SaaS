using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using IVA.HotelManagement.Web.Tenancy;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;

namespace IVA.HotelManagement.Web.Platform;

/// <summary>
/// Tanıtım sitesinin (Cloudflare Pages Function) potansiyel müşteri gönderimi. Kaynak: config bölümü "PlatformLeads"
/// (ör. env <c>PlatformLeads__IntakeToken</c>). Token boşsa ya da 32 karakterden kısaysa uç kapalıdır (503).
/// Token depoya ve loglara yazılmaz.
/// </summary>
public sealed class PlatformLeadIntakeOptions
{
    public const string Section = "PlatformLeads";
    public const int MinimumTokenLength = 32;
    public string? IntakeToken { get; set; }
    /// <summary>Geçerli token ile dakikada en fazla kayıt denemesi (tek gönderici: sitenin sunucu fonksiyonu).</summary>
    public int PermitPerMinute { get; set; } = 20;
    /// <summary>Token'sız ya da yanlış token'lı istekler için IP başına dakikalık sınır.</summary>
    public int UnauthorizedPermitPerMinute { get; set; } = 10;

    public bool Enabled => (IntakeToken?.Trim().Length ?? 0) >= MinimumTokenLength;

    public const int DefaultRetentionMonths = 12, MaximumRetentionMonths = 120;
    /// <summary>
    /// Talepler geliş zamanından bu kadar ay sonra kalıcı silinir (env <c>PlatformLeads__RetentionMonths</c>). Boş, 0 ya da
    /// geçersiz değer otomatik silmeyi kapatmaz: varsayılan 12 ay kullanılır. Üst sınır 120 ay.
    /// </summary>
    public int? RetentionMonths { get; set; }

    public int EffectiveRetentionMonths => RetentionMonths is > 0 ? Math.Min(RetentionMonths.Value, MaximumRetentionMonths) : DefaultRetentionMonths;
}

public static class PlatformLeadIntake
{
    public const string RateLimitPolicy = "platformLeadIntake";

    public static bool Authorized(HttpRequest request, PlatformLeadIntakeOptions options)
    {
        if (!options.Enabled) return false;
        var header = request.Headers.Authorization.ToString();
        const string scheme = "Bearer ";
        if (header.Length <= scheme.Length || !header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return false;
        // Özetler karşılaştırılır: uzunluk farkı da süreye yansımaz.
        var supplied = SHA256.HashData(Encoding.UTF8.GetBytes(header[scheme.Length..].Trim()));
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(options.IntakeToken!.Trim()));
        return CryptographicOperations.FixedTimeEquals(supplied, expected);
    }

    // Geçerli token tek bir ortak kotayı paylaşır; geçersiz istekler IP başına ayrı ve daha dar kotada sayılır. Böylece
    // yanlış token deneyen biri sitenin gerçek gönderimlerini kilitleyemez.
    public static RateLimitPartition<string> Partition(HttpContext http)
    {
        var options = http.RequestServices.GetRequiredService<IOptions<PlatformLeadIntakeOptions>>().Value;
        var valid = Authorized(http.Request, options);
        var key = valid ? "lead:token" : "lead:other:" + (http.Connection.RemoteIpAddress?.ToString() ?? "unknown");
        var permit = Math.Max(1, valid ? options.PermitPerMinute : options.UnauthorizedPermitPerMinute);
        return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        { Window = TimeSpan.FromMinutes(1), PermitLimit = permit, QueueLimit = 0 });
    }
}

/// <summary>
/// Model bağlamadan önce çalışır: tenant host'unda ya da tek otel kurulumunda 404, token yapılandırılmamışsa 503, Bearer
/// token yoksa ya da yanlışsa 401. Gövdeler iç ayrıntı içermez.
/// </summary>
public sealed class PlatformLeadIntakeAttribute : Attribute, IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var services = context.HttpContext.RequestServices;
        var hosting = services.GetRequiredService<IOptions<TenantHostingOptions>>().Value;
        if (!hosting.EnableMultiTenantHosting || !services.GetRequiredService<TenantRequest>().IsPlatform)
        {
            context.Result = new NotFoundResult();
            return;
        }
        var options = services.GetRequiredService<IOptions<PlatformLeadIntakeOptions>>().Value;
        if (!options.Enabled)
        {
            context.Result = new ObjectResult(new { error = "unavailable" }) { StatusCode = StatusCodes.Status503ServiceUnavailable };
            return;
        }
        if (!PlatformLeadIntake.Authorized(context.HttpContext.Request, options))
        {
            context.HttpContext.Response.Headers.WWWAuthenticate = "Bearer";
            context.Result = new ObjectResult(new { error = "unauthorized" }) { StatusCode = StatusCodes.Status401Unauthorized };
        }
    }
}
