extern alias WebHost;

using System.Diagnostics;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using InitialKeyRing = WebHost::IVA.HotelManagement.Web.Services.InitialKeyRing;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class InitialKeyRingTests
{
    [Fact]
    public void FreshInstallPersistsUsableKeyAndRepeatedOperationPreservesItExactly()
    {
        using var fixture = new Storage();
        var output = new StringWriter();
        Assert.Equal(0, InitialKeyRing.Run(fixture.Config(), fixture.Environment, output));
        Assert.Contains("\"Initialized\":true", output.ToString());
        var key = Assert.Single(Directory.GetFiles(fixture.Keys));
        var bytes = File.ReadAllBytes(key);
        var modified = File.GetLastWriteTimeUtc(key);
        var first = DataProtectionProvider.Create(new DirectoryInfo(fixture.Keys),
            b => b.SetApplicationName("IVA.HotelManagement").DisableAutomaticKeyGeneration());
        var protectedValue = first.CreateProtector("test").Protect("synthetic-session");
        var second = DataProtectionProvider.Create(new DirectoryInfo(fixture.Keys),
            b => b.SetApplicationName("IVA.HotelManagement").DisableAutomaticKeyGeneration());
        Assert.Equal("synthetic-session", second.CreateProtector("test").Unprotect(protectedValue));
        Assert.Equal(1, InitialKeyRing.Run(fixture.Config(), fixture.Environment, new StringWriter()));
        Assert.Equal(bytes, File.ReadAllBytes(key));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(key));
        Assert.Single(Directory.GetFiles(fixture.Keys));
        Assert.Empty(Directory.GetFileSystemEntries(fixture.Uploads));
        Assert.DoesNotContain("<masterKey", output.ToString());
        Assert.DoesNotContain(fixture.Root, output.ToString());
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(key));
    }

    [Theory]
    [InlineData("key")]
    [InlineData("media")]
    [InlineData("unknown")]
    [InlineData("lock")]
    public void NonemptyOrRestoredStorageIsRejectedWithoutChangingAnyFile(string kind)
    {
        using var fixture = new Storage();
        var path = Path.Combine(kind == "media" ? fixture.Uploads : fixture.Keys,
            kind == "key" ? "key-restored.xml" : kind == "lock" ? ".iva-initialize.lock" : "operator-note.txt");
        File.WriteAllText(path, "synthetic-existing-content");
        var before = File.ReadAllBytes(path);
        var modified = File.GetLastWriteTimeUtc(path);
        var output = new StringWriter();
        Assert.Equal(1, InitialKeyRing.Run(fixture.Config(), fixture.Environment, output));
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(path));
        Assert.Single(Directory.GetFiles(fixture.Root, "*", SearchOption.AllDirectories));
        Assert.Contains("INITIAL_KEYRING_REJECTED", output.ToString());
        Assert.DoesNotContain("synthetic-existing-content", output.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public void ExplicitOneShotOptInIsRequired(string? enabled)
    {
        using var fixture = new Storage();
        Assert.Equal(1, InitialKeyRing.Run(fixture.Config(enabled), fixture.Environment, new StringWriter()));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("relative")]
    [InlineData("overlap")]
    [InlineData("publish-child")]
    [InlineData("publish-parent")]
    public void InvalidPathsAreRejectedBeforeCreatingDirectories(string kind)
    {
        using var fixture = new Storage();
        var config = fixture.Config();
        config["Storage:DataProtectionKeysPath"] = kind switch
        {
            "missing" => Path.Combine(fixture.Root, "missing"),
            "relative" => "keys-relative",
            "overlap" => Path.Combine(fixture.Uploads, "keys"),
            "publish-child" => Path.Combine(fixture.Environment.ContentRootPath, "keys"),
            _ => fixture.Root
        };
        var directories = Directory.GetDirectories(fixture.Root, "*", SearchOption.AllDirectories).Order().ToArray();
        Assert.Equal(1, InitialKeyRing.Run(config, fixture.Environment, new StringWriter()));
        Assert.Equal(directories, Directory.GetDirectories(fixture.Root, "*", SearchOption.AllDirectories).Order());
        Assert.Empty(Directory.GetFiles(fixture.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ConcurrentInitializersCreateExactlyOneKeyAndLeaveNoLock()
    {
        using var fixture = new Storage();
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            InitialKeyRing.Run(fixture.Config(), fixture.Environment, new StringWriter()))));
        Assert.Equal(new[] { 0, 1 }, results.Order());
        Assert.Single(Directory.GetFiles(fixture.Keys, "key-*.xml"));
        Assert.Single(Directory.GetFileSystemEntries(fixture.Keys));
    }

    [Fact]
    public void UnixSharedDirectoryPermissionsAreRejectedBeforeWritingKeys()
    {
        using var fixture = new Storage();
        if (OperatingSystem.IsWindows())
        {
            // Windows has no Unix mode contract; the equivalent privacy boundary is the operator's ACL.
            Assert.Equal(0, InitialKeyRing.Run(fixture.Config(), fixture.Environment, new StringWriter()));
            return;
        }
        File.SetUnixFileMode(fixture.Keys, UnixFileMode.UserRead | UnixFileMode.UserWrite
            | UnixFileMode.UserExecute | UnixFileMode.GroupRead);
        Assert.Equal(1, InitialKeyRing.Run(fixture.Config(), fixture.Environment, new StringWriter()));
        Assert.Empty(Directory.GetFiles(fixture.Keys));
    }

    [Fact]
    public async Task ActualCommandExitsWithoutDatabaseOrHttpAndRejectsMixedCommandsAndRepeat()
    {
        using var fixture = new Storage();
        var first = await RunCommand(fixture, true, "--initialize-data-protection-keys");
        Assert.Equal(0, first.Code);
        Assert.Contains("\"Initialized\":true", first.Output);
        Assert.DoesNotContain("Now listening", first.Output);
        Assert.DoesNotContain("Host=", first.Output);
        var key = Assert.Single(Directory.GetFiles(fixture.Keys));
        var bytes = File.ReadAllBytes(key);
        Assert.NotEqual(0, (await RunCommand(fixture, true, "--initialize-data-protection-keys")).Code);
        Assert.NotEqual(0, (await RunCommand(fixture, true, "--initialize-data-protection-keys", "--bootstrap-platform-owner")).Code);
        Assert.Equal(bytes, File.ReadAllBytes(key));
        using var disabled = new Storage();
        Assert.NotEqual(0, (await RunCommand(disabled, false, "--initialize-data-protection-keys")).Code);
        Assert.Empty(Directory.GetFiles(disabled.Keys));
    }

    private static async Task<(int Code, string Output)> RunCommand(Storage fixture, bool enabled, params string[] arguments)
    {
        var webRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "IVA.HotelManagement.Web"));
        var framework = Path.GetFileName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        var dll = Path.Combine(webRoot, "bin", "Release", framework, "IVA.HotelManagement.Web.dll");
        Assert.True(File.Exists(dll));
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = webRoot, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(dll);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["DOTNET_ENVIRONMENT"] = "Production";
        start.Environment["Deployment__InitializeEmptyKeyRing"] = enabled.ToString();
        start.Environment["Storage__UploadsPath"] = fixture.Uploads;
        start.Environment["Storage__DataProtectionKeysPath"] = fixture.Keys;
        start.Environment["ConnectionStrings__DefaultConnection"] = "Host=127.0.0.1;Port=1;Database=unreachable_synthetic;Username=invalid;Password=invalid;Timeout=1";
        start.Environment["ASPNETCORE_URLS"] = "invalid://must-not-bind";
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(true); throw; }
        return (process.ExitCode, await stdout + await stderr);
    }

    private sealed class Storage : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "IVA_InitialKeys_" + Guid.NewGuid().ToString("N"));
        public string Uploads => Path.Combine(Root, "uploads");
        public string Keys => Path.Combine(Root, "keys");
        public IWebHostEnvironment Environment { get; }
        public Storage()
        {
            Directory.CreateDirectory(Uploads);
            Directory.CreateDirectory(Keys);
            var publish = Path.Combine(Root, "publish");
            Directory.CreateDirectory(publish);
            Environment = new StorageEnvironment { ContentRootPath = publish, WebRootPath = Path.Combine(publish, "wwwroot") };
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Keys, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        public IConfigurationRoot Config(string? enabled = "true") => new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Storage:UploadsPath"] = Uploads, ["Storage:DataProtectionKeysPath"] = Keys,
                ["Deployment:InitializeEmptyKeyRing"] = enabled }).Build();
        public void Dispose()
        {
            var resolved = Path.GetFullPath(Root);
            if (Path.GetDirectoryName(resolved) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))
                || !Path.GetFileName(resolved).StartsWith("IVA_InitialKeys_", StringComparison.Ordinal)) throw new InvalidOperationException();
            Directory.Delete(resolved, true);
        }
    }

    private sealed class StorageEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "IVA.HotelManagement";
        public string EnvironmentName { get; set; } = "Production";
        public string ContentRootPath { get; set; } = "";
        public string WebRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
