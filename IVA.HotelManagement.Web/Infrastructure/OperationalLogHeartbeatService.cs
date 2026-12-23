using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace IVA.HotelManagement.Web.Infrastructure;

/// <summary>Linux Production stdout pulse. No business state, identifiers or message payloads.</summary>
public sealed class OperationalLogHeartbeatService(IHostEnvironment environment) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    public static bool IsEnabled(IHostEnvironment environment) =>
        OperatingSystem.IsLinux() && environment.IsProduction();

    public static void Register(IServiceCollection services, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(environment);
        if (IsEnabled(environment)) services.AddHostedService<OperationalLogHeartbeatService>();
    }

    public static bool TryWrite(TextWriter output, DateTimeOffset timestamp)
    {
        try
        {
            var json = JsonSerializer.Serialize(new
            {
                format = "iva-operational-heartbeat-v1",
                timestampUtc = timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
            });
            // Priority5 is reserved by this application for pulses; the Serilog formatter uses2/3/4/6/7.
            output.Write("<5>" + json + "\n");
            return true;
        }
        catch (Exception)
        {
            // A diagnostic pulse must not stop reservation processing or disclose a writer exception.
            return false;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!IsEnabled(environment)) return;
        using var timer = new PeriodicTimer(Interval);
        while (!stoppingToken.IsCancellationRequested)
        {
            TryWrite(Console.Out, DateTimeOffset.UtcNow);
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken)) break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
