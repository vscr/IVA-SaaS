namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Panelin açılması (ilk kurulum bitti, <see cref="SetupCompletedKey"/>) ile misafir sitesinin yayına çıkması
/// (<see cref="PublishedKey"/>) ayrı kararlardır. Misafir sitesi yalnız kurulum bittiyse ve site açıkça kapatılmamışsa açıktır.
/// <b>Yayın anahtarı yoksa site yayında sayılır</b>: anahtar yalnız yeni sihirbazla yazılır; kurulumu önceden bitmiş
/// hiçbir otel bu değişiklikle kapanmaz.
/// </summary>
public static class SitePublication
{
    public const string SetupCompletedKey = "setup_completed";
    public const string PublishedKey = "site_published";
    public const string PublishedAtKey = "site_published_at";

    public static bool IsTrue(string? value) => string.Equals(value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    public static bool IsExplicitlyUnpublished(string? published) =>
        string.Equals(published?.Trim(), "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>Misafir sitesi açık mı?</summary>
    public static bool IsPublicOpen(string? setupCompleted, string? published) =>
        IsTrue(setupCompleted) && !IsExplicitlyUnpublished(published);
}
