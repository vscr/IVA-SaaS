using System.Diagnostics;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class ChannexR1A12DoctorCliProcessTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ClosedAndStaleDoctorCliProcessesReturnFailureBeforeAnyRemoteRead()
    {
        const string property = "11111111-1111-4111-8111-111111111111";
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var connection = $"Host=localhost;Database={database};Username=postgres;Password=postgres";
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connection).Options;
        var webRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "IVA.HotelManagement.Web"));
        // Same target framework folder as this test assembly (bin/Release/<tfm>/), so a stale older build is never run.
        var targetFramework = Path.GetFileName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        var webDll = Path.Combine(webRoot, "bin", "Release", targetFramework, "IVA.HotelManagement.Web.dll");
        Assert.True(File.Exists(webDll), $"Build the Release Web project before the CLI process test: {webDll}");
        await using var db = new ApplicationDbContext(options, SingleTenantCompatibility.CreateContext());
        try
        {
            await db.Database.MigrateAsync();
            var tenant = new Tenant { Id = SingleTenantCompatibility.TenantId, Slug = "legacy-hotel", Name = "Legacy Hotel",
                IsActive = true, AllowedModulesJson = "[\"" + ModuleKeys.ChannelChannex + "\"]",
                ChannexWebhookEnabled = false, ChannexWebhookPropertyId = property };
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync();

            var closed = await RunDoctorAsync(webDll, webRoot, connection, property);
            Assert.Equal(1, closed.ExitCode);
            Assert.DoesNotContain("Channex: sağlıklı", closed.Stdout);
            Assert.Contains("platform tarafından etkinleştirilmedi", closed.Stderr);

            tenant.ChannexWebhookEnabled = true;
            tenant.ChannexWebhookPropertyId = "55555555-5555-4555-8555-555555555555";
            await db.SaveChangesAsync();
            var stale = await RunDoctorAsync(webDll, webRoot, connection, property);
            Assert.Equal(1, stale.ExitCode);
            Assert.DoesNotContain("Channex: sağlıklı", stale.Stdout);
            Assert.Contains("bağlantısı geçersiz", stale.Stderr);
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException();
            Npgsql.NpgsqlConnection.ClearAllPools();
            await db.Database.EnsureDeletedAsync();
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunDoctorAsync(
        string webDll, string webRoot, string connection, string property)
    {
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = webRoot, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(webDll);
        start.ArgumentList.Add("--channex-doctor");
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["DOTNET_ENVIRONMENT"] = "Production";
        start.Environment["Tenancy__EnableMultiTenantHosting"] = "false";
        start.Environment["ConnectionStrings__DefaultConnection"] = connection;
        start.Environment["Channex__Enabled"] = "true";
        start.Environment["Channex__ApiKey"] = "synthetic-doctor-key";
        start.Environment["Channex__PropertyId"] = property;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Doctor process did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        return (process.ExitCode, await stdout, await stderr);
    }
}
