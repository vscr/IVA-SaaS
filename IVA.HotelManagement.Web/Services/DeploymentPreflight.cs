using System.Text.Json;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Web.Services;

/// <summary>Read-only configuration/schema inspection. Does not start HTTP, workers, seed or migrations.</summary>
public static class DeploymentPreflight
{
    public sealed record Check(string Code, bool Passed);
    public sealed record Report(string Scope, bool ProductionAccepted, List<Check> Checks,
        string[] AppliedMigrations, string[] PendingMigrations, string[] Unverified);

    public static async Task<int> RunAsync(IServiceProvider services, IConfiguration config, IWebHostEnvironment environment,
        TextWriter output, CancellationToken ct = default)
    {
        var checks = new List<Check>
        {
            new("multi-tenant-flags", config.GetValue("Tenancy:EnableMultiTenantHosting", false) && config.GetValue("Tenancy:PilotConfirmed", false)),
            new("startup-migrations-explicitly-disabled", bool.TryParse(config["Database:ApplyMigrationsOnStartup"], out var autoMigration) && !autoMigration),
            new("secure-cookies", config.GetValue("Tenancy:RequireSecureCookies", true)),
            new("platform-hosts-configured", (config.GetSection("Platform:Hosts").Get<string[]>() ?? []) is { Length: > 0 } hosts
                && hosts.All(h => Uri.CheckHostName(h) == UriHostNameType.Dns && !h.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))),
            new("platform-owners-configured", (config.GetSection("Platform:Owners").Get<string[]>() ?? []).Any(v => !string.IsNullOrWhiteSpace(v)))
        };
        // The deployment operator must select a security baseline from official release guidance.
        // A local comparison does not claim to discover the newest security release.
        checks.Add(new("runtime-meets-configured-baseline",
            Version.TryParse(config["Deployment:MinimumRuntimeVersion"], out var minimumRuntime)
            && minimumRuntime.Major == 10 && Environment.Version >= minimumRuntime));
        var configuredPaths = Path.IsPathFullyQualified(config["Storage:UploadsPath"] ?? "")
            && Path.IsPathFullyQualified(config["Storage:DataProtectionKeysPath"] ?? "");
        checks.Add(new("persistent-storage-explicit", configuredPaths));
        if (configuredPaths)
        {
            try
            {
                var paths = PersistentStoragePaths.Resolve(config, environment, createDirectories: false);
                checks.Add(new("persistent-storage-separated-existing", Directory.Exists(paths.UploadsPath) && Directory.Exists(paths.DataProtectionKeysPath)));
                checks.Add(new("data-protection-keyring-present", Directory.Exists(paths.DataProtectionKeysPath)
                    && Directory.EnumerateFiles(paths.DataProtectionKeysPath, "key-*.xml", SearchOption.TopDirectoryOnly).Any()));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
            {
                checks.Add(new("persistent-storage-valid", false));
            }
        }

        string[] applied = [], pending = [];
        // Configuration errors need no database connection. No arbitrary path, principal, connection
        // string, provider exception, ciphertext or guest content is included in this report.
        if (checks.All(c => c.Passed))
        {
            try
            {
                await using var scope = services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var connected = await db.Database.CanConnectAsync(ct);
                checks.Add(new("database-connectivity", connected));
                if (connected)
                {
                    applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
                    pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToArray();
                    checks.Add(new("database-has-no-unknown-migrations", !applied.Except(db.Database.GetMigrations(), StringComparer.Ordinal).Any()));
                    checks.Add(new("schema-at-packaged-version", pending.Length == 0 && applied.Length > 0));
                    checks.Add(new("model-matches-migration-snapshot", !db.Database.HasPendingModelChanges()));
                    var conflicts = await new TenantCatalogService(db).FindIntegrityConflictsAsync(ct);
                    checks.Add(new("tenant-domain-owner-integrity", conflicts.Count == 0));
                    checks.Add(new("active-tenants-have-verified-domain-and-owner", !await db.Tenants.AsNoTracking().AnyAsync(t => t.IsActive
                        && (!t.Domains.Any(d => d.VerifiedAt != null)
                            || !t.Memberships.Any(m => m.IsActive && m.Role == IVA.HotelManagement.Core.Entities.TenantRole.Owner)), ct)));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                checks.Add(new("database-inspection-completed", false));
            }
        }
        var report = new Report("read-only-configuration-and-schema", false, checks, applied, pending,
        [
            "DNS, domain ownership, TLS, proxy forwarding and external HTTP smoke",
            "Storage write permission, key decryption, key protection at rest and replica sharing",
            "Scheduled off-host backup, consistent database/files/keyring restore and RPO/RTO",
            "Migration rehearsal, previous-application compatibility and rollback data reconciliation",
            "Target-server sustained HTTP load, disk/CPU/memory capacity and operational alert delivery"
        ]);
        await output.WriteLineAsync(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        return checks.All(c => c.Passed) ? 0 : 1;
    }
}
