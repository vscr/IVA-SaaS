using System.Text;

namespace IVA.HotelManagement.Infrastructure.Services.Tenancy;

/// <summary>
/// PostgreSQL advisory kilitleri bigint (64-bit) anahtar ister. String kaynak adını
/// (ör. "IVA.Job:CheckInReminder:&lt;tenant&gt;") deterministik, işlem-ötesi kararlı bir
/// 64-bit değere (FNV-1a) çevirir; böylece tüm örnekler aynı kaynak için aynı kilidi paylaşır.
/// </summary>
internal static class AdvisoryLockKey
{
    public static long From(string resource)
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var hash = offset;
        foreach (var b in Encoding.UTF8.GetBytes(resource))
        {
            hash ^= b;
            hash *= prime;
        }
        return unchecked((long)hash);
    }
}
