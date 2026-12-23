using System.Globalization;
using System.Text.RegularExpressions;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>Panel money text: TR grouped amounts or ungrouped dot/comma decimals, at most two decimal places.</summary>
public static class MoneyInput
{
    public static bool TryParse(string? text, out decimal amount)
    {
        amount = 0;
        var value = text?.Trim().Replace("₺", "", StringComparison.Ordinal).Replace("TRY", "", StringComparison.OrdinalIgnoreCase).Trim();
        if (string.IsNullOrEmpty(value) || value.Length > 40) return false;
        if (Regex.IsMatch(value, @"^\d+(?:[.,]\d{1,2})?$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking))
            value = value.Replace(',', '.');
        else if (Regex.IsMatch(value, @"^\d{1,3}(?:\.\d{3})+(?:,\d{1,2})?$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking))
            value = value.Replace(".", "").Replace(',', '.');
        else return false;
        return decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount);
    }
}
