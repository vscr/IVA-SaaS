using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Prova online ödeme testi: misafir onay/ödeme sayfaları formda antiforgery token üretir. Yalnız "no-store" yazılınca
// ASP.NET başlığı "no-cache, no-store" ile değiştirip her istekte Warning basıyordu (sayfa zaten önbelleğe alınmıyordu).
public sealed class GuestPageCacheHeaderTests
{
    [Fact]
    public void Guest_page_headers_match_antiforgery_and_log_no_override_warning()
    {
        var (antiforgery, logs, services) = Antiforgery();
        var guest = new DefaultHttpContext { RequestServices = services };
        GuestReservationAccess.ProtectResponse(guest.Response);
        antiforgery.GetAndStoreTokens(guest);

        Assert.DoesNotContain(logs.Messages, m => m.Contains("Cache-Control", StringComparison.Ordinal));
        Assert.Equal("no-cache, no-store", guest.Response.Headers.CacheControl.ToString());
        Assert.Equal("no-cache", guest.Response.Headers.Pragma.ToString());
        Assert.Equal("no-referrer", guest.Response.Headers["Referrer-Policy"].ToString());

        // Kontrol: eski başlık aynı uyarıyı üretir (test uyarıyı gerçekten yakalıyor).
        var old = new DefaultHttpContext { RequestServices = services };
        old.Response.Headers.CacheControl = "no-store";
        antiforgery.GetAndStoreTokens(old);
        Assert.Contains(logs.Messages, m => m.Contains("Cache-Control", StringComparison.Ordinal));
    }

    private static (IAntiforgery, CapturingLogs, IServiceProvider) Antiforgery()
    {
        var logs = new CapturingLogs();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddAntiforgery();
        var provider = services.BuildServiceProvider();
        return (provider.GetRequiredService<IAntiforgery>(), logs, provider);
    }

    private sealed class CapturingLogs : ILoggerProvider, ILogger
    {
        public List<string> Messages { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) lock (Messages) Messages.Add(formatter(state, exception));
        }
        public void Dispose() { }
    }
}
