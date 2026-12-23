using System.Security.Cryptography;
using System.Text;

namespace IVA.HotelManagement.Infrastructure.Services.NestPay;

/// <summary>NestPay ver3: UTF-8, case-insensitive alphabetical field order, escaped values, SHA-512/Base64.</summary>
public static class NestPayHash
{
    public static string Escape(string value) => value.Replace(@"\", @"\\").Replace("|", @"\|");

    public static string Compute(IReadOnlyDictionary<string, string?> fields, string storeKey, bool response = false)
    {
        if (fields.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != fields.Count)
            throw new ArgumentException("Yinelenen banka alanı.");
        var values = fields.Where(f => !f.Key.Equals("hash", StringComparison.OrdinalIgnoreCase)
                && !f.Key.Equals("encoding", StringComparison.OrdinalIgnoreCase)
                && !(response && f.Key.Equals("countdown", StringComparison.OrdinalIgnoreCase)))
            .OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase).Select(f => Escape(f.Value ?? ""));
        var input = string.Join("|", values) + "|" + Escape(storeKey);
        return Convert.ToBase64String(SHA512.HashData(Encoding.UTF8.GetBytes(input)));
    }

    public static bool Verify(IReadOnlyDictionary<string, string?> fields, string storeKey)
    {
        try
        {
            var signature = fields.SingleOrDefault(f => f.Key.Equals("hash", StringComparison.OrdinalIgnoreCase)).Value;
            if (string.IsNullOrWhiteSpace(signature) || signature.Length != 88) return false;
            return CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(Compute(fields, storeKey, response: true)),
                Convert.FromBase64String(signature));
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException) { return false; }
    }
}
