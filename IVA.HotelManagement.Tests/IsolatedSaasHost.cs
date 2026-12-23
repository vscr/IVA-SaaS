extern alias WebHost;

using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using WebHost::IVA.HotelManagement.Web.Extensions;
using WebHost::IVA.HotelManagement.Web.Services;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Real Kestrel/MVC/cookies/antiforgery, without inheriting appsettings/user-secret values or an existing database,
// hosted integrations or external HTTP. Each instance owns its disposable database and files.
internal sealed class IsolatedSaasHost : IAsyncDisposable
{
    public const string PlatformHost = "platform.acceptance.localhost";
    public const string PlatformEmail = "platform@example.test";
    public const string Password = "Synthetic123!";
    private readonly string database;
    private readonly bool persistentKeys;
    private string AdminConnectionString => $"Host=localhost;Database={database};Username=postgres;Password=postgres;Maximum Pool Size=50";
    private string ConnectionString => DatabaseRoles?.RuntimeConnection ?? AdminConnectionString;
    internal PostgresRuntimeRoles? DatabaseRoles { get; private set; }
    private readonly string files = Path.Combine(Path.GetTempPath(), "iva-saas-acceptance-" + Guid.NewGuid().ToString("N"));
    private WebApplication? app;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, IsolatedSaasHost> Active = new();
    private readonly Dictionary<string, string> mfaKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> usedMfaCodes = [];
    public IServiceProvider Services => app!.Services;
    public string UploadsPath => Path.Combine(files, "uploads");
    public int Port { get; private set; }

    // Production adds the exception handler and HSTS; nothing else in the pipeline depends on the environment.
    private readonly string environment;

    private IsolatedSaasHost(bool migrationRehearsal, bool persistentKeys, string environment)
    {
        database = (migrationRehearsal ? "IVA_MigrationRehearsal_" : "IVA_TenantIsolation_") + Guid.NewGuid().ToString("N");
        this.persistentKeys = persistentKeys;
        this.environment = environment;
    }

    public static async Task<IsolatedSaasHost> StartAsync(int jobConcurrency = 1, int jobTimeoutSeconds = 300,
        bool migrationRehearsal = false, Action<IServiceCollection>? configureServices = null, bool persistentKeys = false,
        bool restrictedDatabaseRole = false, string environment = "Development")
    {
        var host = new IsolatedSaasHost(migrationRehearsal, persistentKeys, environment);
        try
        {
            if (restrictedDatabaseRole)
            {
                if (migrationRehearsal) throw new InvalidOperationException("Role rehearsal owns only its fresh tenant database.");
                host.DatabaseRoles = new PostgresRuntimeRoles(host.database);
                await host.DatabaseRoles.PrepareAsync();
            }
            await host.StartCoreAsync(jobConcurrency, jobTimeoutSeconds, configureServices);
            return host;
        }
        catch { await host.DisposeAsync(); throw; }
    }

    // Recreates DI, caches, Kestrel and DataProtection from the same owned database/files. This is a
    // graceful application-host recreation in one test process, not an OS crash or database restart.
    public async Task RestartAsync(int jobConcurrency = 1, int jobTimeoutSeconds = 300,
        Action<IServiceCollection>? configureServices = null)
    {
        if (!persistentKeys || app == null) throw new InvalidOperationException("Restart acceptance requires persistent test keys and a running host.");
        await app.StopAsync();
        Active.TryRemove(Port, out _);
        await app.DisposeAsync();
        app = null;
        await StartCoreAsync(jobConcurrency, jobTimeoutSeconds, configureServices, initialize: false);
    }

    private async Task StartCoreAsync(int jobConcurrency, int jobTimeoutSeconds, Action<IServiceCollection>? configureServices,
        bool initialize = true)
    {
        var repository = FindRepository();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(WebHost::IVA.HotelManagement.Web.Controllers.SetupController).Assembly.GetName().Name,
            ContentRootPath = Path.Combine(repository, "IVA.HotelManagement.Web"),
            EnvironmentName = environment,
            Args = []
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = ConnectionString,
            ["Tenancy:EnableMultiTenantHosting"] = "true",
            ["Tenancy:PilotConfirmed"] = "true",
            ["Tenancy:RequireSecureCookies"] = "false",
            ["Platform:Hosts:0"] = PlatformHost,
            ["Platform:Owners:0"] = PlatformEmail,
            ["Database:ApplyMigrationsOnStartup"] = "false",
            ["Database:SeedDataOnStartup"] = "false",
            ["Tenancy:SyncTranslationsOnStartup"] = "false",
            ["Tenancy:Jobs:MaxConcurrency"] = jobConcurrency.ToString(),
            ["Tenancy:Jobs:TenantTimeoutSeconds"] = jobTimeoutSeconds.ToString()
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        Directory.CreateDirectory(UploadsPath);
        Directory.CreateDirectory(Path.Combine(files, "keys"));
        builder.Services.AddSingleton(new PersistentStoragePaths(UploadsPath, Path.Combine(files, "keys")));
        builder.Services.AddSingleton(new IVA.HotelManagement.Infrastructure.Services.ImageVariantService(UploadsPath));
        if (persistentKeys)
            builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(files, "keys")))
                .SetApplicationName("IVA.IsolatedSaasAcceptance");
        else builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddDatabase(builder.Configuration).AddApplicationIdentity()
            .AddApplicationServices(builder.Configuration).AddWebInfrastructure()
            .AddForwardedHeaderSupport(builder.Configuration).AddApplicationRateLimiting();
        // Tests can supply a fake payment provider. Keep external HTTP and workers disabled afterwards.
        configureServices?.Invoke(builder.Services);
        builder.Services.AddSingleton<IHttpMessageHandlerBuilderFilter, NoExternalHttpFilter>();
        // Keep ASP.NET hosting services; disable only the application's background integrations.
        foreach (var worker in builder.Services.Where(d => d.ServiceType == typeof(IHostedService)
                     && d.ImplementationType?.Namespace?.StartsWith("IVA.HotelManagement", StringComparison.Ordinal) == true).ToArray())
            builder.Services.Remove(worker);
        app = builder.Build();
        app.UseApplicationPipeline().MapApplicationRoutes().MapHealthEndpoint();
        if (initialize) await using (var scope = Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            if (DatabaseRoles == null) await db.Database.MigrateAsync();
            else Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            Assert.Empty(await db.Tenants.ToListAsync());
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.True((await users.CreateAsync(new ApplicationUser
                { UserName = PlatformEmail, Email = PlatformEmail, FullName = "Synthetic Platform", EmailConfirmed = true }, Password)).Succeeded);
        }
        await app.StartAsync();
        Port = new Uri(Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()).Port;
        Assert.True(Active.TryAdd(Port, this));
    }

    public HttpClient Client(string host, CookieContainer? cookies = null, bool useCookies = true)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = useCookies, CookieContainer = cookies ?? new CookieContainer(),
            ConnectCallback = async (context, ct) =>
            {
                if (context.DnsEndPoint.Port != Port || !context.DnsEndPoint.Host.EndsWith(".localhost", StringComparison.Ordinal))
                    throw new InvalidOperationException("Acceptance client only connects to the isolated host.");
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                try { await socket.ConnectAsync(IPAddress.Loopback, Port, ct); return new NetworkStream(socket, ownsSocket: true); }
                catch { socket.Dispose(); throw; }
            }
        };
        return new HttpClient(handler) { BaseAddress = new Uri($"http://{host}:{Port}"), Timeout = TimeSpan.FromSeconds(45) };
    }

    public static async Task<string> PageAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    public static JsonElement WizardConfig(string html)
    {
        var config = Regex.Match(html, "data-wizard-config=\"([^\"]+)\"");
        Assert.True(config.Success, "The wizard form is missing its configuration.");
        using var json = JsonDocument.Parse(WebUtility.HtmlDecode(config.Groups[1].Value));
        return json.RootElement.Clone();
    }

    public static string Input(string html, string name)
    {
        var tag = Regex.Matches(html, "<input\\b[^>]*>", RegexOptions.IgnoreCase)
            .Select(m => m.Value).FirstOrDefault(t => Regex.IsMatch(t, $"\\bname=\"{Regex.Escape(name)}\""));
        Assert.NotNull(tag);
        return WebUtility.HtmlDecode(Regex.Match(tag, "\\bvalue=\"([^\"]*)\"").Groups[1].Value);
    }

    public static async Task<HttpResponseMessage> PostAsync(HttpClient client, string page, string action,
        Dictionary<string, string> form)
    {
        form["__RequestVerificationToken"] = Input(await PageAsync(client, page), "__RequestVerificationToken");
        return await client.PostAsync(action, new FormUrlEncodedContent(form));
    }

    public static bool IsPlatform(HttpClient client) =>
        string.Equals(client.BaseAddress?.Host, PlatformHost, StringComparison.OrdinalIgnoreCase);
    // The hotel panel signs in under /Admin, the platform console under /Platform.
    public static string LoginPath(HttpClient client) => IsPlatform(client) ? "/Platform/Login" : "/Admin/Login";
    public static string TwoFactorPath(HttpClient client) => IsPlatform(client) ? "/Platform/TwoFactor" : "/Admin/TwoFactor";

    public static async Task LoginAsync(HttpClient client, string email)
    {
        using var result = await PostAsync(client, LoginPath(client), LoginPath(client),
            new() { ["Email"] = email, ["Password"] = Password });
        Assert.Equal(HttpStatusCode.Redirect, result.StatusCode);
        if (result.Headers.Location?.OriginalString == TwoFactorPath(client))
        {
            Assert.True(Active.TryGetValue(client.BaseAddress!.Port, out var host));
            var page = await PageAsync(client, TwoFactorPath(client));
            var key = Regex.Match(page, "<code id=\"setup-key\">([A-Z2-7]+)</code>").Groups[1].Value;
            if (key.Length > 0) host!.mfaKeys[email] = key;
            else Assert.True(host!.mfaKeys.TryGetValue(email, out key));
            var code = new[] { 0, -1, 1, -2, 2 }.Select(offset => MfaTestCodes.At(key!, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30 + offset))
                .FirstOrDefault(candidate => host!.usedMfaCodes.Add(email + ":" + candidate));
            Assert.NotNull(code);
            using var completion = await PostAsync(client, TwoFactorPath(client), TwoFactorPath(client), new() { ["code"] = code! });
            if (completion.StatusCode == HttpStatusCode.OK)
                Assert.Contains("id=\"recovery-codes\"", await completion.Content.ReadAsStringAsync());
            else Assert.Equal(HttpStatusCode.Redirect, completion.StatusCode);
        }
    }

    public static async Task AssertPlatformLoginRejectedAsync(HttpClient client, string email)
    {
        Assert.True(IsPlatform(client));
        using var result = await PostAsync(client, "/Platform/Login", "/Platform/Login",
            new() { ["Email"] = email, ["Password"] = Password });
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Null(result.Headers.Location);
        Assert.Contains("E-posta veya şifre hatalı.", WebUtility.HtmlDecode(await result.Content.ReadAsStringAsync()));
        Assert.DoesNotContain(result.Headers.TryGetValues("Set-Cookie", out var headers) ? headers : [],
            h => h.StartsWith("IVA.Tenant.Identity=", StringComparison.Ordinal));
    }

    public static string FindRepository()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "IVA.HotelManagement.slnx"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository was not found.");
    }

    public async ValueTask DisposeAsync()
    {
        Active.TryRemove(Port, out _);
        if (app != null)
            await app.StopAsync();
        // Cleanup must also work when recreation failed before a new service provider was built.
        if (!Regex.IsMatch(database, "^IVA_(TenantIsolation|MigrationRehearsal)_[0-9a-f]{32}$")) throw new InvalidOperationException();
        if (app != null)
            await app.DisposeAsync();
        await using (var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(AdminConnectionString).Options))
            await db.Database.EnsureDeletedAsync();
        if (DatabaseRoles != null) await DatabaseRoles.DeleteRolesAsync();
        var resolved = Path.GetFullPath(files);
        if (Path.GetDirectoryName(resolved) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))
            || !Path.GetFileName(resolved).StartsWith("iva-saas-acceptance-", StringComparison.Ordinal)) throw new InvalidOperationException();
        if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
    }

    private sealed class NoExternalHttp : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => throw new InvalidOperationException("External HTTP is disabled in the isolated SaaS acceptance host.");
    }

    private sealed class NoExternalHttpFilter : IHttpMessageHandlerBuilderFilter
    {
        public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
        {
            next(builder);
            // Override even typed clients that supplied their own primary handler.
            builder.PrimaryHandler.Dispose();
            builder.PrimaryHandler = new NoExternalHttp();
        };
    }
}
