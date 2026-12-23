using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace IVA.HotelManagement.Web.Services;

// Explicit first-install operation only. Existing/restored keys are never replaced or removed.
public static class InitialKeyRing
{
    public static int Run(IConfiguration configuration, IWebHostEnvironment environment, TextWriter output)
    {
        string? ownedLock = null;
        FileStream? handle = null;
        try
        {
            Require(configuration.GetValue<bool>("Deployment:InitializeEmptyKeyRing"));
            Require(Path.IsPathFullyQualified(configuration["Storage:UploadsPath"] ?? "")
                && Path.IsPathFullyQualified(configuration["Storage:DataProtectionKeysPath"] ?? ""));
            var paths = PersistentStoragePaths.Resolve(configuration, environment, createDirectories: false);
            Require(Directory.Exists(paths.UploadsPath) && Directory.Exists(paths.DataProtectionKeysPath));
            Require(!Directory.EnumerateFileSystemEntries(paths.UploadsPath).Any()
                && !Directory.EnumerateFileSystemEntries(paths.DataProtectionKeysPath).Any());
            if (!OperatingSystem.IsWindows())
                Require((File.GetUnixFileMode(paths.DataProtectionKeysPath)
                    & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                        | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) == 0);
            var candidate = Path.Combine(paths.DataProtectionKeysPath, ".iva-initialize.lock");
            handle = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            ownedLock = candidate;
            Require(Directory.EnumerateFileSystemEntries(paths.DataProtectionKeysPath).Single() == candidate
                && !Directory.EnumerateFileSystemEntries(paths.UploadsPath).Any());
            var directory = new DirectoryInfo(paths.DataProtectionKeysPath);
            var provider = DataProtectionProvider.Create(directory, b => b.SetApplicationName("IVA.HotelManagement"));
            var probe = RandomNumberGenerator.GetBytes(32);
            var purpose = "IVA.Deployment.InitialKeyRing.v1";
            var encrypted = provider.CreateProtector(purpose).Protect(probe);
            var files = Directory.EnumerateFiles(paths.DataProtectionKeysPath, "key-*.xml").ToArray();
            Require(files.Length == 1 && Directory.EnumerateFileSystemEntries(paths.DataProtectionKeysPath).Count() == 2
                && !PersistentStoragePaths.IsLink(files[0]) && new FileInfo(files[0]).Length > 0);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(files[0], UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var readback = DataProtectionProvider.Create(directory,
                b => b.SetApplicationName("IVA.HotelManagement").DisableAutomaticKeyGeneration());
            Require(CryptographicOperations.FixedTimeEquals(probe, readback.CreateProtector(purpose).Unprotect(encrypted)));
            handle.Dispose(); handle = null;
            File.Delete(ownedLock); ownedLock = null;
            output.WriteLine(JsonSerializer.Serialize(new { Scope = "first-install-empty-keyring", Initialized = true,
                KeysCreated = 1, ExistingKeysChanged = false, ProductionAccepted = false }));
            return 0;
        }
        catch (Exception)
        {
            output.WriteLine("{\"Scope\":\"first-install-empty-keyring\",\"Initialized\":false,\"Code\":\"INITIAL_KEYRING_REJECTED\",\"ProductionAccepted\":false}");
            return 1;
        }
        finally
        {
            handle?.Dispose();
            // Only our newly created lock is removed; generated or restored key files are preserved on failure.
            if (ownedLock != null) try { File.Delete(ownedLock); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static void Require(bool condition)
    { if (!condition) throw new InvalidOperationException("INITIAL_KEYRING_REJECTED"); }
}
