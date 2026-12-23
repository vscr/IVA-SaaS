using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Tests;

internal sealed class SecretLogProbe : ILoggerProvider, ILogger
{
    public ConcurrentBag<string> Lines { get; } = [];
    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel level) => true;
    public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? error, Func<TState, Exception?, string> formatter)
        => Lines.Add(formatter(state, error) + error?.ToString());
    public void Dispose() { }
}
