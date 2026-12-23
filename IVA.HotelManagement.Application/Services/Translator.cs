using IVA.HotelManagement.Core.Interfaces;
using Microsoft.AspNetCore.Http;

namespace IVA.HotelManagement.Application.Services;

public class Translator : ITranslator
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public Translator(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    private HttpContext? Context => _httpContextAccessor.HttpContext;

    private Dictionary<string, string> Translations =>
        Context?.Items["Translations"] as Dictionary<string, string>
        ?? new Dictionary<string, string>();

    public string Lang =>
        Context?.Items["Lang"]?.ToString() ?? "tr";

    public bool IsRtl =>
        Context?.Items["IsRtl"] as bool? ?? false;

    public string NativeName =>
        Context?.Items["LangNativeName"]?.ToString() ?? "Türkçe";

    public string FlagIcon =>
        Context?.Items["LangFlagIcon"]?.ToString() ?? "🇹🇷";

    public string this[string key]
    {
        get
        {
            if (Translations.TryGetValue(key, out var value) && !string.IsNullOrEmpty(value))
                return value;

            // Fallback: key'in kendisini [key] olarak göster (debug kolaylığı)
            return $"[{key}]";
        }
    }

    public string Url(string path)
    {
        // TR: prefix'siz URL (/Room, /)
        // EN/AR: prefix'li URL (/en/Room, /ar/Room)
        if (string.IsNullOrEmpty(path) || path == "/")
            return Lang == "tr" ? "/" : $"/{Lang}";

        path = path.TrimStart('/');
        return Lang == "tr" ? $"/{path}" : $"/{Lang}/{path}";
    }
}