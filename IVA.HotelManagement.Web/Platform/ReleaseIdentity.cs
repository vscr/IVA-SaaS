using System.Reflection;
using System.Text.RegularExpressions;

namespace IVA.HotelManagement.Web.Platform;

// Çalışan sürümün commit'i. Yayın aracı (scripts/linux/new-release.py) derlemeye -p:SourceRevisionId=<commit> verir;
// SDK bunu AssemblyInformationalVersion'ın "+" sonrasına yazar. Bulunamazsa null (yerel/elle derleme).
public sealed partial class ReleaseIdentity(string? commit)
{
    public string? Commit { get; } = commit != null && CommitPattern().IsMatch(commit) ? commit : null;

    /// <summary>Panelde gösterilen kısa commit (7 karakter, yayın klasörü adıyla aynı); bilinmiyorsa null. Yalnız oturum açmış
    /// otel yöneticisi ve platform sahibi ekranlarında gösterilir, anonim sayfalarda yok.</summary>
    public string? ShortCommit => Commit?[..7];

    public static ReleaseIdentity FromAssembly(Assembly assembly) =>
        FromInformationalVersion(assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    public static ReleaseIdentity FromInformationalVersion(string? version)
    {
        var plus = version?.IndexOf('+') ?? -1;
        return new ReleaseIdentity(plus >= 0 ? version![(plus + 1)..] : null);
    }

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex CommitPattern();
}
