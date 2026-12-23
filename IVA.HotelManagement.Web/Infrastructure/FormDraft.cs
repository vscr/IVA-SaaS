using System.Text.Json;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ViewFeatures;

namespace IVA.HotelManagement.Web.Infrastructure;

/// <summary>
/// Hatalı POST'ta Post/Redirect/Get: girilen değerler ve doğrulama hataları TempData'ya JSON olarak yazılır, kullanıcı formun
/// GET adresine döner ve sayfa oradan aynı değerlerle çizilir (iletişim formu ve tema taslağındaki TempData deseni).
/// Böylece hata sayfası POST adresinde açılmaz, F5 formu yeniden göndermez, keep-place.js aynı yolun yerini korur.
/// Şifre gibi gizli alanlar taslağa konmaz; bunu çağıran denetleyici seçer.
/// </summary>
public static class FormDraft
{
    public sealed record Error(string Key, string? Attempted, List<string> Messages);
    public sealed record Envelope<T>(T Form, List<Error> Errors);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void Save<T>(ITempDataDictionary tempData, string key, T form, ModelStateDictionary modelState)
    {
        var errors = modelState
            .Where(entry => entry.Value is { Errors.Count: > 0 })
            .Select(entry => new Error(entry.Key, entry.Value!.AttemptedValue,
                entry.Value.Errors.Select(e => string.IsNullOrWhiteSpace(e.ErrorMessage) ? "Geçersiz değer." : e.ErrorMessage).ToList()))
            .ToList();
        tempData[key] = JsonSerializer.Serialize(new Envelope<T>(form, errors), Json);
    }

    /// <summary>Taslağı okur ve TempData'dan siler; yoksa ya da bozuksa null.</summary>
    public static Envelope<T>? Take<T>(ITempDataDictionary tempData, string key) where T : class
    {
        if (tempData[key] is not string json) return null;
        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope<T>>(json, Json);
            return envelope?.Form is null ? null : envelope with { Errors = envelope.Errors ?? [] };
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Hataları yeniden ekler; bağlanamayan değer (ör. sayı alanına yazı) yazıldığı gibi alanda kalır.</summary>
    public static void ApplyTo<T>(this Envelope<T> envelope, ModelStateDictionary modelState)
    {
        foreach (var error in envelope.Errors)
        {
            if (error.Attempted != null) modelState.SetModelValue(error.Key, error.Attempted, error.Attempted);
            foreach (var message in error.Messages) modelState.AddModelError(error.Key, message);
        }
    }
}
