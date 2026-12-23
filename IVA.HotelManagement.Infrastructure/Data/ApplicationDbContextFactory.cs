using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using System.Text.Json;

namespace IVA.HotelManagement.Infrastructure.Data;

/// <summary>
/// EF Core design-time factory.
///
/// dotnet ef commands should be able to create ApplicationDbContext without
/// booting the Web application. This avoids startup-time dependencies such as
/// Serilog SQL sink, hosted services, setup redirects, or automatic seeding
/// from interfering with migrations on a fresh database.
/// </summary>
public sealed class ApplicationDbContextFactory : IDesignTimeDbContextFactory<ApplicationDbContext>
{
    private const string FallbackConnectionString =
        "Host=localhost;Port=5432;Database=HotelManagementDb;Username=postgres;Password=postgres";

    public ApplicationDbContext CreateDbContext(string[] args)
    {
        // Match runtime (Program.cs): DateTime -> `timestamp without time zone`, lenient on Kind.
        AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

        var connectionString =
            Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
            ?? ReadConnectionStringFromSettings("appsettings.Development.json")
            ?? ReadConnectionStringFromSettings("appsettings.json")
            ?? FallbackConnectionString;

        var optionsBuilder = new DbContextOptionsBuilder<ApplicationDbContext>();
        optionsBuilder.UseNpgsql(
            connectionString,
            npgsql => npgsql.MigrationsAssembly("IVA.HotelManagement.Infrastructure"));

        return new ApplicationDbContext(optionsBuilder.Options);
    }

    private static string? ReadConnectionStringFromSettings(string fileName)
    {
        var filePath = FindSettingsFile(fileName);
        if (filePath is null || !File.Exists(filePath))
        {
            return null;
        }

        try
        {
            using var stream = File.OpenRead(filePath);
            using var json = JsonDocument.Parse(stream);

            if (json.RootElement.TryGetProperty("ConnectionStrings", out var connectionStrings)
                && connectionStrings.TryGetProperty("DefaultConnection", out var defaultConnection))
            {
                var value = defaultConnection.GetString();
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
        }
        catch
        {
            // Design-time factory must not fail just because a settings file is missing/malformed.
            // The fallback connection string below is enough for local development.
        }

        return null;
    }

    private static string? FindSettingsFile(string fileName)
    {
        var directory = new DirectoryInfo(Directory.GetCurrentDirectory());

        for (var i = 0; i < 10 && directory is not null; i++)
        {
            var directPath = Path.Combine(directory.FullName, fileName);
            if (File.Exists(directPath))
            {
                return directPath;
            }

            var webProjectPath = Path.Combine(directory.FullName, "IVA.HotelManagement.Web", fileName);
            if (File.Exists(webProjectPath))
            {
                return webProjectPath;
            }

            directory = directory.Parent;
        }

        return null;
    }
}
