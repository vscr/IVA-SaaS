using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Test-only identities and credentials. Always a new localhost database; never takes a
// connection string, database or role name from the environment/operator.
internal sealed class PostgresRuntimeRoles(string database)
{
    private readonly string suffix = Guid.NewGuid().ToString("N");
    public string Owner => "iva_o_" + suffix;
    public string Migrator => "iva_m_" + suffix;
    public string App => "iva_a_" + suffix;
    private const string SyntheticPassword = "Synthetic-Role-Only-123!";
    public string AdminConnection => Connection("postgres", "postgres");
    public string RuntimeConnection => Connection(App, SyntheticPassword);
    public string MigrationConnection => new NpgsqlConnectionStringBuilder(Connection(Migrator, SyntheticPassword))
        { Options = "-c role=" + Owner }.ConnectionString;

    private string Connection(string role, string password) => new NpgsqlConnectionStringBuilder
    {
        Host = "localhost", Database = database, Username = role, Password = password,
        Pooling = false, IncludeErrorDetail = false
    }.ConnectionString;

    public async Task PrepareAsync()
    {
        Assert.Matches("^IVA_TenantIsolation_[0-9a-f]{32}$", database);
        await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(AdminConnection) { Database = "postgres" }.ConnectionString);
        await admin.OpenAsync();
        foreach (var statement in new[]
        {
            $"CREATE ROLE {Owner} NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS",
            $"CREATE ROLE {Migrator} LOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD '{SyntheticPassword}'",
            $"CREATE ROLE {App} LOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD '{SyntheticPassword}'",
            $"GRANT {Owner} TO {Migrator} WITH INHERIT FALSE, SET TRUE, ADMIN FALSE",
            $"CREATE DATABASE \"{database}\" OWNER {Owner}"
        }) await ExecuteAsync(admin, statement);
        await using (var owner = new NpgsqlConnection(MigrationConnection))
        {
            await owner.OpenAsync();
            await ExecuteAsync(owner, $"ALTER SCHEMA public OWNER TO {Owner}");
            Assert.Equal(Owner, await ScalarAsync(owner, "SELECT current_user"));
        }
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(MigrationConnection).Options);
        await db.Database.MigrateAsync();
        await ApplyGrantsAsync();
    }

    public async Task ApplyGrantsAsync(string? expectedDatabase = null)
    {
        await using var connection = new NpgsqlConnection(MigrationConnection);
        await connection.OpenAsync();
        await using var settings = new NpgsqlCommand("SELECT set_config('iva.roles.owner', @owner, false), set_config('iva.roles.migrator', @migrator, false), set_config('iva.roles.app', @app, false), set_config('iva.roles.database', @database, false)", connection);
        settings.Parameters.AddWithValue("owner", Owner);
        settings.Parameters.AddWithValue("migrator", Migrator);
        settings.Parameters.AddWithValue("app", App);
        settings.Parameters.AddWithValue("database", expectedDatabase ?? database);
        await settings.ExecuteNonQueryAsync();
        var sql = await File.ReadAllTextAsync(Path.Combine(IsolatedSaasHost.FindRepository(), "deploy", "linux", "postgresql-runtime-grants.sql"));
        await ExecuteAsync(connection, sql);
    }

    // Called only after the owned database and all its app providers have been disposed.
    public async Task DeleteRolesAsync()
    {
        await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(AdminConnection) { Database = "postgres" }.ConnectionString);
        await admin.OpenAsync();
        foreach (var role in new[] { App, Migrator, Owner })
            await ExecuteAsync(admin, $"DROP ROLE IF EXISTS {role}");
    }

    public static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 90 };
        await command.ExecuteNonQueryAsync();
    }

    public static async Task<object?> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }
}
