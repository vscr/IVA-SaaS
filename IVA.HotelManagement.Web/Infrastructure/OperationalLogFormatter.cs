using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Serilog;
using Serilog.Events;
using Serilog.Formatting;

namespace IVA.HotelManagement.Web.Infrastructure;

/// <summary>
/// Linux production console contract: severity, UTC, logger category, event id, the unrendered message template and
/// the exception type. Property values are never rendered; only the allow-listed identifiers <c>Job</c> and
/// <c>ErrorType</c> are copied, and only when they look like code identifiers. <c>TenantId</c> is copied only as a GUID,
/// and <c>Reason</c> only as one line of at most 300 characters without control characters; product code passes Reason
/// solely for code-built messages (ChannexStagingException). A template reaches the journal as
/// written in code, so product code must not build templates from data (a source scan test enforces it).
/// </summary>
public sealed partial class OperationalLogFormatter : ITextFormatter
{
    public const string FormatName = "iva-operational-log-v2";
    private const int MaxTemplateLength = 500;
    private const int MaxReasonLength = 300;
    private static readonly string[] DetailNames = ["Job", "ErrorType"];
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public void Format(LogEvent logEvent, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        ArgumentNullException.ThrowIfNull(output);
        var priority = logEvent.Level switch
        {
            LogEventLevel.Verbose or LogEventLevel.Debug => 7,
            LogEventLevel.Information => 6,
            LogEventLevel.Warning => 4,
            LogEventLevel.Error => 3,
            LogEventLevel.Fatal => 2,
            _ => throw new ArgumentOutOfRangeException(nameof(logEvent))
        };
        Dictionary<string, string>? detail = null;
        foreach (var name in DetailNames)
            if (Identifier(logEvent, name) is { } value) (detail ??= [])[name] = value;
        if (TenantId(logEvent) is { } tenantId) (detail ??= [])["TenantId"] = tenantId;
        if (Reason(logEvent) is { } reason) (detail ??= [])["Reason"] = reason;
        // A single write prevents payload newlines, exception bodies and properties from becoming records.
        var json = JsonSerializer.Serialize(new
        {
            format = FormatName,
            timestampUtc = logEvent.Timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            level = logEvent.Level.ToString(),
            category = Identifier(logEvent, "SourceContext"),
            eventId = EventId(logEvent),
            template = Template(logEvent.MessageTemplate.Text),
            errorType = logEvent.Exception?.GetType().FullName,
            detail
        }, Json);
        output.Write("<" + priority.ToString(CultureInfo.InvariantCulture) + ">" + json + "\n");
    }

    public static void ConfigureConsole(LoggerConfiguration configuration, bool isProduction)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (OperatingSystem.IsLinux() && isProduction)
            configuration.WriteTo.Console(new OperationalLogFormatter());
        else
            configuration.WriteTo.Console();
    }

    // Templates are code constants. Any control character means the text did not come from a normal constant, so the
    // whole template is dropped rather than cleaned.
    private static string? Template(string text) =>
        text.Any(char.IsControl) ? null : text.Length <= MaxTemplateLength ? text : text[..MaxTemplateLength];

    private static string? Identifier(LogEvent logEvent, string name) =>
        logEvent.Properties.TryGetValue(name, out var value) && value is ScalarValue { Value: string text } && SafeIdentifier().IsMatch(text)
            ? text : null;

    // A GUID value or a string that is exactly a GUID; anything else (a name, an e-mail) is dropped.
    private static string? TenantId(LogEvent logEvent) =>
        logEvent.Properties.TryGetValue("TenantId", out var value) && value is ScalarValue scalar
            ? scalar.Value switch
            {
                Guid guid => guid.ToString("D"),
                string text when Guid.TryParseExact(text, "D", out var parsed) => parsed.ToString("D"),
                _ => null
            }
            : null;

    // Code-built failure text only. A control character means it is not such a message, so it is dropped, not cleaned.
    private static string? Reason(LogEvent logEvent) =>
        logEvent.Properties.TryGetValue("Reason", out var value) && value is ScalarValue { Value: string text }
            && text.Length > 0 && !text.Any(char.IsControl)
            ? text.Length <= MaxReasonLength ? text : text[..MaxReasonLength]
            : null;

    private static int? EventId(LogEvent logEvent) =>
        logEvent.Properties.TryGetValue("EventId", out var value) && value is StructureValue structure
            && structure.Properties.FirstOrDefault(p => p.Name == "Id")?.Value is ScalarValue { Value: int id } && id != 0
            ? id : null;

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_.+`]{0,199}$")]
    private static partial Regex SafeIdentifier();
}
