using System.Buffers.Binary;
using System.Security.Cryptography;

namespace IVA.HotelManagement.Tests;

// Independent RFC 6238 client, only for fake accounts in owned isolated hosts.
internal static class MfaTestCodes
{
    public static string At(string key, long step)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>();
        var buffer = 0;
        var bits = 0;
        foreach (var c in key)
        {
            buffer = (buffer << 5) | alphabet.IndexOf(c);
            bits += 5;
            if (bits >= 8) { bits -= 8; bytes.Add((byte)(buffer >> bits)); }
        }
        Span<byte> time = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(time, step);
        var hash = HMACSHA1.HashData(bytes.ToArray(), time);
        var offset = hash[^1] & 15;
        var number = BinaryPrimitives.ReadInt32BigEndian(hash.AsSpan(offset, 4)) & 0x7fffffff;
        return (number % 1000000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }
}
