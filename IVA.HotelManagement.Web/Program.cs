using IVA.HotelManagement.Web.Extensions;
using Microsoft.AspNetCore.DataProtection;

// PostgreSQL geçişi: mevcut uygulama DateTime kolonlarını (StartDate, CreatedAt, ...) çoğunlukla
// Kind=Unspecified/Local üretiyor. Legacy davranış, DateTime'ı `timestamp without time zone`'a eşler
// ve Kind'a toleranslıdır; böylece her tarih alanını UTC'ye çevirmeye gerek kalmaz. Herhangi bir
// Npgsql işleminden ÖNCE ayarlanmalıdır.
AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;

var bootstrapOwner = args.Contains("--bootstrap-platform-owner", StringComparer.Ordinal);
var deploymentPreflight = args.Contains("--deployment-preflight", StringComparer.Ordinal);
var initializeKeys = args.Contains("--initialize-data-protection-keys", StringComparer.Ordinal);
if (initializeKeys && args.Length != 1)
{
    Console.Out.WriteLine("{\"Initialized\":false,\"Code\":\"INITIAL_KEYRING_REJECTED\"}");
    Environment.ExitCode = 1;
    return;
}
var builder = WebApplication.CreateBuilder(args.Where(arg => arg != "--channex-doctor" && arg != "--bootstrap-platform-owner" && arg != "--deployment-preflight" && arg != "--initialize-data-protection-keys").ToArray());

// Fresh installation only: no database services, host, HTTP or background workers are started.
if (initializeKeys)
{
    builder.Logging.ClearProviders();
    Environment.ExitCode = IVA.HotelManagement.Web.Services.InitialKeyRing.Run(
        builder.Configuration, builder.Environment, Console.Out);
    return;
}

// Inspect before storage/logging/application-service initialization. No directory/key creation,
// migrations, seed, HTTP serving or background integrations are permitted in this command.
if (deploymentPreflight)
{
    builder.Logging.ClearProviders();
    builder.Services.AddDatabase(builder.Configuration);
    using var preflightApp = builder.Build();
    Environment.ExitCode = await IVA.HotelManagement.Web.Services.DeploymentPreflight.RunAsync(
        preflightApp.Services, preflightApp.Configuration, preflightApp.Environment, Console.Out);
    return;
}

// One-shot Identity operation. Building this minimal host does not start HTTP, workers, migrations or seed.
if (bootstrapOwner)
{
    builder.Services.AddDatabase(builder.Configuration).AddApplicationIdentity();
    using var bootstrapApp = builder.Build();
    Environment.ExitCode = await IVA.HotelManagement.Web.Platform.PlatformOwnerBootstrap.RunAsync(
        bootstrapApp.Services, bootstrapApp.Configuration);
    return;
}

var storagePaths = IVA.HotelManagement.Web.Services.PersistentStoragePaths.Resolve(
    builder.Configuration, builder.Environment);
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(storagePaths.DataProtectionKeysPath))
    .SetApplicationName("IVA.HotelManagement");
builder.Services.AddSingleton(storagePaths);
builder.Services.AddSingleton(_ => new IVA.HotelManagement.Infrastructure.Services.ImageVariantService(storagePaths.UploadsPath));

builder.ConfigureApplicationLogging();

builder.Services
    .AddDatabase(builder.Configuration)
    .AddApplicationIdentity()
    .AddApplicationServices(builder.Configuration)
    .AddWebInfrastructure()
    .AddForwardedHeaderSupport(builder.Configuration)
    .AddApplicationRateLimiting();

var app = builder.Build();

// Readback-based diagnostic command: skips HTTP serving, seed tasks and hosted workers.
if (args.Contains("--channex-doctor"))
{
    using var scope = app.Services.CreateScope();
    try
    {
        var doctor = scope.ServiceProvider.GetRequiredService<IVA.HotelManagement.Infrastructure.Services.Channels.ChannexRuntime>();
        var report = await doctor.DoctorReportAsync(CancellationToken.None);
        foreach (var error in report.Errors) Console.Error.WriteLine(error);
        // Exit codes: 0 = healthy and fully read back (full, or full_primary: per_person plans verified by their primary
        // occupancy price, the only one Channex reads back), 1 = needs attention, 2 = healthy but OBP read-back only partial.
        var partial = report.Errors.Count == 0 && report.Readback.Status == IVA.HotelManagement.Infrastructure.Services.Channels.ChannexReadbackStatus.Partial;
        var primaryOnly = report.Errors.Count == 0 && report.Readback.Status == IVA.HotelManagement.Infrastructure.Services.Channels.ChannexReadbackStatus.FullPrimary;
        Console.WriteLine(report.Errors.Count > 0 ? "Channex: kontrol gerekiyor."
            : partial ? $"Channex: sağlıklı, ancak OBP okuması kısmi doğrulandı. {report.Readback.Summary}"
            : primaryOnly ? $"Channex: sağlıklı (full_primary). {report.Readback.Summary}"
            : "Channex: sağlıklı.");
        Environment.ExitCode = report.Errors.Count > 0 ? 1 : partial ? 2 : 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine(ex is IVA.HotelManagement.Infrastructure.Services.Channels.ChannexStagingException ? ex.Message : "Channex kontrolü tamamlanamadı. Yapılandırma/veritabanı/API erişimini kontrol edin.");
        Environment.ExitCode = 1;
    }
    return;
}

app.UseApplicationPipeline();
app.MapApplicationRoutes();
app.MapHealthEndpoint();

await app.RunDatabaseStartupTasksAsync();

app.Run();
