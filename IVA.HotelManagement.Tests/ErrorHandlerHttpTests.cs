using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Prova Channex testi (03.11.2026): 16 KB üstü webhook istemciye 413 döndü ama üç err kaydı bıraktı, çünkü hata
// işleyici isteği yeniden çalıştırırken otel bağlamını ikinci kez atamaya çalışıp çöktü. Production boru hattı.
public sealed partial class TenantHttpIsolationAcceptanceTests
{
    private const string FailureHeader = "X-Synthetic-Failure";

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task OversizedBodiesAreRejectedWithoutAnErrorRecord()
    {
        var logs = new LevelLogCapture();
        await using var host = await IsolatedSaasHost.StartAsync(environment: "Production",
            configureServices: s => s.AddSingleton<ILoggerProvider>(logs));
        var hotel = await HotelAsync(host, "body-limit");
        using var client = host.Client(hotel.Host);
        var start = logs.Entries.Count; // Kurulumda EF'in boş veritabanı denemesi kendi err kaydını yazar.

        var json = "{\"event\":\"booking\",\"property_id\":\"" + new string('x', 20_000) + "\"}";
        using (var webhook = await client.PostAsync("/api/channex/webhook", new StringContent(json, Encoding.UTF8, "application/json")))
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, webhook.StatusCode);
        // Form gövdesini MVC okur ve sınır aşımını model hatasına çevirir; eylem 400 döner, istisna yok.
        using (var callback = await client.PostAsync("/Reservation/PaymentCallback?cid=x",
                   new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = new string('t', 10_000) })))
            Assert.Equal(HttpStatusCode.BadRequest, callback.StatusCode);

        var entries = logs.Entries.Skip(start).ToList();
        Assert.True(!entries.Any(e => e.Level >= LogLevel.Error), logs.ToString());
        Assert.Single(entries, e => e.Level == LogLevel.Information
            && e.Message == "Client request rejected: 413 POST IVA.HotelManagement.Web.Controllers.Api.ChannexWebhookController.Receive (IVA.HotelManagement.Web)");
        // Uç adı yazılır; gövde ve yol değil.
        Assert.DoesNotContain(entries, e => e.Category.EndsWith(".ClientRequestErrorMiddleware", StringComparison.Ordinal)
            && (e.Message.Contains("xxxx") || e.Message.Contains("/api/") || e.Message.Contains("cid=")));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task UnexpectedErrorOnAHotelHostShowsTheErrorPage()
    {
        var logs = new LevelLogCapture();
        await using var host = await IsolatedSaasHost.StartAsync(environment: "Production", configureServices: s =>
        {
            s.AddSingleton<ILoggerProvider>(logs);
            s.Configure<MvcOptions>(o => o.Filters.Add(new SyntheticFailureFilter()));
        });
        var hotel = await HotelAsync(host, "error-page");
        using var client = host.Client(hotel.Host);
        var start = logs.Entries.Count;

        using (var page = new HttpRequestMessage(HttpMethod.Get, "/"))
        {
            page.Headers.Add(FailureHeader, "1");
            using var response = await client.SendAsync(page);
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.Contains("Referans Kodu", await response.Content.ReadAsStringAsync());
        }
        using (var webhook = new HttpRequestMessage(HttpMethod.Post, "/api/channex/webhook")
               { Content = new StringContent("{\"event\":\"booking\",\"property_id\":\"x\"}", Encoding.UTF8, "application/json") })
        {
            webhook.Headers.Add(FailureHeader, "1");
            using var response = await client.SendAsync(webhook);
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.Contains("Referans Kodu", await response.Content.ReadAsStringAsync());
        }

        // Asıl istisna kaydı kalır (gerçek hata); hata işleyicinin kendi çöküşü ve sunucu kaydı yok.
        var entries = logs.Entries.Skip(start).ToList();
        var errors = entries.Where(e => e.Level >= LogLevel.Error).ToList();
        Assert.True(errors.Count == 2, logs.ToString());
        Assert.All(errors, e => Assert.Equal("Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware", e.Category));
        Assert.All(errors, e => Assert.Equal(1, e.EventId));
        Assert.All(errors, e => Assert.IsType<ApplicationException>(e.Exception));
    }

    private sealed class SyntheticFailureFilter : IActionFilter
    {
        public void OnActionExecuting(ActionExecutingContext context)
        {
            var http = context.HttpContext;
            if (http.Request.Headers.ContainsKey(FailureHeader) && http.Features.Get<IExceptionHandlerFeature>() == null)
                throw new ApplicationException("SYNTHETIC_FAILURE");
        }

        public void OnActionExecuted(ActionExecutedContext context) { }
    }

    private sealed class LevelLogCapture : ILoggerProvider
    {
        public sealed record Entry(string Category, LogLevel Level, int EventId, string Message, Exception? Exception);
        private readonly ConcurrentQueue<Entry> entries = new();
        public IReadOnlyList<Entry> Entries => entries.ToArray();
        public ILogger CreateLogger(string name) => new Sink(name, entries);
        public void Dispose() { }
        public override string ToString() => string.Join('\n', Entries.Where(e => e.Level >= LogLevel.Information)
            .Select(e => $"{e.Level} {e.Category}[{e.EventId}] {e.Message} {e.Exception?.GetType().Name}"));
        private sealed class Sink(string category, ConcurrentQueue<Entry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel level) => level >= LogLevel.Information;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => entries.Enqueue(new Entry(category, level, id.Id, formatter(state, exception), exception));
        }
    }
}
