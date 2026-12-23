using System.Text.RegularExpressions;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Test infrastructure only. Each test still owns its database, seed, files and keys.
// xUnit creates this once per test class and awaits cleanup after all its cases.
public sealed class MigratedPostgreSqlTemplate : IAsyncLifetime
{
    private readonly string database = "IVA_TestSchema_" + Guid.NewGuid().ToString("N");
    private bool created;
    private bool ready;
    internal string DatabaseName => database;
    internal const string AdminConnection = "Host=localhost;Database=postgres;Username=postgres;Password=postgres;Pooling=false";

    public async Task InitializeAsync()
    {
        // Preserve the existing opt-in for local SQL tests, including skipped collections.
        if (Environment.GetEnvironmentVariable("IVA_RUN_SQL_TESTS") != "1") return;
        if (created) throw new InvalidOperationException("Schema template already initialized.");
        await using var admin = new NpgsqlConnection(AdminConnection);
        await admin.OpenAsync();
        await Execute(admin, $"CREATE DATABASE \"{database}\"");
        created = true;
        try
        {
            await using (var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres;Pooling=false").Options))
            {
                await db.Database.MigrateAsync();
                // No application seed or test data may ever enter the shared source.
                var connection = (NpgsqlConnection)db.Database.GetDbConnection();
                await connection.OpenAsync();
                var tables = new List<string>();
                await using (var command = new NpgsqlCommand("SELECT tablename FROM pg_tables WHERE schemaname='public' AND tablename<>'__EFMigrationsHistory'", connection))
                await using (var reader = await command.ExecuteReaderAsync())
                    while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
                foreach (var table in tables)
                {
                    await using var command = new NpgsqlCommand($"SELECT EXISTS (SELECT 1 FROM public.\"{table.Replace("\"", "\"\"")}\")", connection);
                    if ((bool)(await command.ExecuteScalarAsync())!)
                        throw new InvalidOperationException("Schema template contains application rows.");
                }
            }
            // No pooled template sessions; disallow connections so tests cannot seed it accidentally.
            await Execute(admin, $"ALTER DATABASE \"{database}\" WITH ALLOW_CONNECTIONS false");
            ready = true;
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    public async Task CreateDatabaseAsync(string target)
    {
        if (!Regex.IsMatch(target, "\\AIVA_TenantRecovery_[0-9a-f]{32}\\z", RegexOptions.CultureInvariant))
            throw new ArgumentException("Only a new disposable fixture database is allowed.", nameof(target));
        if (!ready) throw new InvalidOperationException("Schema template is not ready.");
        await using var admin = new NpgsqlConnection(AdminConnection);
        await admin.OpenAsync();
        // PostgreSQL refuses an existing target. Never overwrite or delete it on failure.
        await Execute(admin, $"CREATE DATABASE \"{target}\" TEMPLATE \"{database}\"");
    }

    public async Task DisposeAsync()
    {
        ready = false;
        if (!created) return;
        if (!Regex.IsMatch(database, "\\AIVA_TestSchema_[0-9a-f]{32}\\z", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("Refusing unowned template cleanup.");
        await using var admin = new NpgsqlConnection(AdminConnection);
        await admin.OpenAsync();
        await Execute(admin, $"DROP DATABASE \"{database}\" WITH (FORCE)");
        created = false;
    }

    private static async Task Execute(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
