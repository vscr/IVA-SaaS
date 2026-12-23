namespace IVA.HotelManagement.Web.Infrastructure;

/// <summary>Only rooted panel destinations on the current host; query/fragment values remain opaque.</summary>
public static class AdminPwaLink
{
    public const int MaximumLength = 4096;
    public static string Normalize(string? target)
    {
        if (string.IsNullOrEmpty(target) || target.Length > MaximumLength || target.Any(char.IsControl)) return "/Admin";
        var end = target.IndexOfAny(['?', '#']);
        var path = end < 0 ? target : target[..end];
        if (!path.Equals("/Admin", StringComparison.OrdinalIgnoreCase) && !path.StartsWith("/Admin/", StringComparison.OrdinalIgnoreCase)) return "/Admin";
        if (path.Contains("%2f", StringComparison.OrdinalIgnoreCase) || path.Contains("%5c", StringComparison.OrdinalIgnoreCase)) return "/Admin";
        var decoded = Uri.UnescapeDataString(path);
        if (decoded.Contains("//", StringComparison.Ordinal) || decoded.Contains('%')
            || decoded.Split('/').Any(s => s is "." or "..")
            || decoded.Any(c => !char.IsLetterOrDigit(c) && c is not ('/' or '-' or '_' or '.'))) return "/Admin";
        return target;
    }
}
