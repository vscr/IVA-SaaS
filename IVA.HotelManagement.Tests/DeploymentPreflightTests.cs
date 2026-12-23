extern alias WebHost;

using System.Diagnostics;
using System.Text.Json;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;
using Preflight = WebHost::IVA.HotelManagement.Web.Services.DeploymentPreflight;

namespace IVA.HotelManagement.Tests;

public sealed class DeploymentPreflightTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ReadOnlyInspectionChecksSchemaAndNeverClaimsProductionAcceptance()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var keys = Path.Combine(Path.GetDirectoryName(host.UploadsPath)!, "keys");
        // Deliberately only metadata: successful decryption is an explicit unverified check.
        await File.WriteAllTextAsync(Path.Combine(keys, "key-synthetic.xml"), "<synthetic/>");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tenancy:EnableMultiTenantHosting"] = "true", ["Tenancy:PilotConfirmed"] = "true",
            ["Database:ApplyMigrationsOnStartup"] = "false", ["Tenancy:RequireSecureCookies"] = "true",
            ["Platform:Hosts:0"] = "platform.example.test", ["Platform:Owners:0"] = "owner@example.test",
            ["Deployment:MinimumRuntimeVersion"] = Environment.Version.ToString(),
            ["Storage:UploadsPath"] = host.UploadsPath, ["Storage:DataProtectionKeysPath"] = keys
        }).Build();
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var before = (await db.Database.GetAppliedMigrationsAsync()).ToArray();
        var environment = host.Services.GetRequiredService<IWebHostEnvironment>();
        var output = new StringWriter();
        Assert.Equal(0, await Preflight.RunAsync(host.Services, config, environment, output));
        var report = JsonSerializer.Deserialize<Preflight.Report>(output.ToString())!;
        Assert.False(report.ProductionAccepted);
        Assert.All(report.Checks, c => Assert.True(c.Passed, c.Code));
        Assert.Empty(report.PendingMigrations);
        Assert.Contains(report.Unverified, s => s.Contains("RPO/RTO"));
        Assert.Equal(before, await db.Database.GetAppliedMigrationsAsync());
        Assert.Empty(await db.Tenants.ToListAsync());
        Assert.Single(Directory.GetFiles(keys));

        // Simulate unapplied and unknown history in THIS disposable database only. Inspector must
        // report both and must never apply/revert a migration or repair the history itself.
        var latest = before[^1];
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = {latest}");
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES ({"20990101000000_Unknown"}, {"10.0.0"})");
        output = new StringWriter();
        Assert.Equal(1, await Preflight.RunAsync(host.Services, config, environment, output));
        report = JsonSerializer.Deserialize<Preflight.Report>(output.ToString())!;
        Assert.Contains(latest, report.PendingMigrations);
        Assert.Contains(report.Checks, c => c.Code == "database-has-no-unknown-migrations" && !c.Passed);
        Assert.DoesNotContain(latest, await db.Database.GetAppliedMigrationsAsync());
        Assert.Contains("20990101000000_Unknown", await db.Database.GetAppliedMigrationsAsync());
    }

    [Fact]
    public async Task CommandDoesNotCreateStorageOrStartApplicationWhenConfigurationFails()
    {
        var repository = IsolatedSaasHost.FindRepository();
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var web = Path.Combine(repository, "IVA.HotelManagement.Web");
        var dll = Path.Combine(web, "bin", configuration, "net10.0", "IVA.HotelManagement.Web.dll");
        Assert.True(File.Exists(dll));
        var scratch = Path.Combine(repository, "tmp", "saas-readiness", "preflight-" + Guid.NewGuid().ToString("N"));
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = web, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add(dll);
        start.ArgumentList.Add("--deployment-preflight");
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["DOTNET_ENVIRONMENT"] = "Production";
        // Invalid baseline guarantees the read-only check never opens any configured database.
        start.Environment["Deployment__MinimumRuntimeVersion"] = "99.0.0";
        start.Environment["Storage__UploadsPath"] = Path.Combine(scratch, "uploads");
        start.Environment["Storage__DataProtectionKeysPath"] = Path.Combine(scratch, "keys");
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(deadline.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.Equal(1, process.ExitCode);
        var report = JsonSerializer.Deserialize<Preflight.Report>(await stdout)!;
        await stderr; // Never print host configuration/provider messages from child output.
        Assert.False(report.ProductionAccepted);
        Assert.DoesNotContain(report.Checks, c => c.Code == "database-connectivity");
        Assert.False(Directory.Exists(scratch));
    }
}
