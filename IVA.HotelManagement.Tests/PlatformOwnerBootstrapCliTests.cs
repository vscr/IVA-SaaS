using System.Diagnostics;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class PlatformOwnerBootstrapCliTests
{
    private const string Email = "bootstrap-owner@example.test";
    private const string Password = "Abcdefghi12!"; // Exactly twelve: the valid bootstrap boundary.

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task CreatesOwnerOnceWithoutTenantMembershipOrPasswordReset()
    {
        await WithDisposableDatabaseAsync(async (db, connection, webDll, webRoot) =>
        {
            var first = await RunAsync(webDll, webRoot, connection, Email, "Platform Owner", Password, Email);
            Assert.Equal(0, first.ExitCode);
            db.ChangeTracker.Clear();
            var user = await db.Users.SingleAsync();
            var originalHash = user.PasswordHash;
            Assert.Equal(Email, user.Email);
            Assert.Equal("Platform Owner", user.FullName);
            Assert.NotNull(originalHash);
            Assert.NotEqual(PasswordVerificationResult.Failed,
                new PasswordHasher<ApplicationUser>().VerifyHashedPassword(user, originalHash!, Password));
            Assert.Contains(await db.UserClaims.Where(c => c.UserId == user.Id).ToListAsync(),
                c => c.ClaimType == "iva:platform-owner-bootstrap" && c.ClaimValue == "v1");
            Assert.Empty(await db.TenantMemberships.ToListAsync());
            Assert.Empty(await db.Tenants.ToListAsync());

            var again = await RunAsync(webDll, webRoot, connection, Email, "Changed Name", "ChangedPass123!", Email);
            Assert.Equal(0, again.ExitCode);
            db.ChangeTracker.Clear();
            var after = await db.Users.SingleAsync();
            Assert.Equal(user.Id, after.Id);
            Assert.Equal(originalHash, after.PasswordHash);
            Assert.Equal("Platform Owner", after.FullName);
            Assert.Empty(await db.TenantMemberships.ToListAsync());
        });
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RejectsExistingTenantAccountEvenWhenAllowlisted()
    {
        await WithDisposableDatabaseAsync(async (db, connection, webDll, webRoot) =>
        {
            var tenant = new Tenant { Id = Guid.NewGuid(), Slug = "tenant-a", Name = "Tenant A", IsActive = true };
            var user = new ApplicationUser
            {
                Id = Guid.NewGuid().ToString(), UserName = Email, NormalizedUserName = Email.ToUpperInvariant(),
                Email = Email, NormalizedEmail = Email.ToUpperInvariant(), FullName = "Existing Tenant User",
                PasswordHash = "original-password-hash"
            };
            db.Tenants.Add(tenant);
            db.Users.Add(user);
            db.TenantMemberships.Add(new TenantMembership
            {
                TenantId = tenant.Id, UserId = user.Id, Role = TenantRole.Owner, IsActive = true
            });
            await db.SaveChangesAsync();

            var result = await RunAsync(webDll, webRoot, connection, Email, "Platform Owner", Password, Email);
            Assert.NotEqual(0, result.ExitCode);
            db.ChangeTracker.Clear();
            var after = await db.Users.SingleAsync();
            Assert.Equal(user.Id, after.Id);
            Assert.Equal("original-password-hash", after.PasswordHash);
            Assert.Empty(await db.UserClaims.Where(c => c.UserId == user.Id).ToListAsync());
            Assert.Single(await db.TenantMemberships.ToListAsync());
        });
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RejectsMissingInvalidAndUnallowlistedConfigurationWithoutWritingUser()
    {
        await WithDisposableDatabaseAsync(async (db, connection, webDll, webRoot) =>
        {
            var attempts = new[]
            {
                (Email: (string?)null, Name: (string?)"Platform Owner", Password: (string?)Password, Allowed: (string?)Email),
                (Email: (string?)Email, Name: (string?)null, Password: (string?)Password, Allowed: (string?)Email),
                (Email: (string?)Email, Name: (string?)"Platform Owner", Password: (string?)null, Allowed: (string?)Email),
                (Email: (string?)Email, Name: (string?)"Platform Owner", Password: (string?)Password, Allowed: (string?)null),
                (Email: (string?)"not-an-email", Name: (string?)"Platform Owner", Password: (string?)Password, Allowed: (string?)"not-an-email"),
                (Email: (string?)Email, Name: (string?)new string('X', 101), Password: (string?)Password, Allowed: (string?)Email),
                (Email: (string?)Email, Name: (string?)"Platform Owner", Password: (string?)"short", Allowed: (string?)Email),
                (Email: (string?)Email, Name: (string?)"Platform Owner", Password: (string?)"Abcdefgh12!", Allowed: (string?)Email),
                (Email: (string?)Email, Name: (string?)"Platform Owner", Password: (string?)Password, Allowed: (string?)"someone-else@example.test")
            };
            foreach (var attempt in attempts)
            {
                var result = await RunAsync(webDll, webRoot, connection, attempt.Email, attempt.Name, attempt.Password, attempt.Allowed);
                Assert.True(result.ExitCode != 0, $"Invalid bootstrap unexpectedly succeeded: {result.Stdout} {result.Stderr}");
                db.ChangeTracker.Clear();
                Assert.Empty(await db.Users.ToListAsync());
                Assert.Empty(await db.UserClaims.ToListAsync());
                Assert.Empty(await db.Tenants.ToListAsync());
            }
        });
    }

    private static async Task WithDisposableDatabaseAsync(
        Func<ApplicationDbContext, string, string, string, Task> assertion)
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var connection = $"Host=localhost;Database={database};Username=postgres;Password=postgres";
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connection).Options;
        var webRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "IVA.HotelManagement.Web"));
        // Same target framework folder as this test assembly (bin/Release/<tfm>/), so a stale older build is never run.
        var targetFramework = Path.GetFileName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        var webDll = Path.Combine(webRoot, "bin", "Release", targetFramework, "IVA.HotelManagement.Web.dll");
        Assert.True(File.Exists(webDll), $"Build the Release Web project before the CLI process test: {webDll}");
        await using var db = new ApplicationDbContext(options);
        try
        {
            await db.Database.MigrateAsync();
            await assertion(db, connection, webDll, webRoot);
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException();
            Npgsql.NpgsqlConnection.ClearAllPools();
            await db.Database.EnsureDeletedAsync();
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(
        string webDll, string webRoot, string connection, string? email, string? name, string? password, string? allowed)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = webRoot, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        start.ArgumentList.Add(webDll);
        start.ArgumentList.Add("--bootstrap-platform-owner");
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["DOTNET_ENVIRONMENT"] = "Production";
        start.Environment["Tenancy__EnableMultiTenantHosting"] = "false";
        start.Environment["ConnectionStrings__DefaultConnection"] = connection;
        start.Environment.Remove("IVA_BOOTSTRAP_OWNER_EMAIL");
        start.Environment.Remove("IVA_BOOTSTRAP_OWNER_FULL_NAME");
        start.Environment.Remove("IVA_BOOTSTRAP_OWNER_PASSWORD");
        start.Environment.Remove("Platform__Owners__0");
        if (email is not null) start.Environment["IVA_BOOTSTRAP_OWNER_EMAIL"] = email;
        if (name is not null) start.Environment["IVA_BOOTSTRAP_OWNER_FULL_NAME"] = name;
        if (password is not null) start.Environment["IVA_BOOTSTRAP_OWNER_PASSWORD"] = password;
        if (allowed is not null) start.Environment["Platform__Owners__0"] = allowed;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Bootstrap process did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        return (process.ExitCode, await stdout, await stderr);
    }
}
