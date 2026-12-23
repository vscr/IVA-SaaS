using System.Net.Sockets;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace IVA.HotelManagement.Infrastructure.Services;

public class EmailService : IEmailService
{
    // Süre sınırları (14.11.2026). Barındırma sağlayıcısı giden SMTP portunu sessizce düşürünce (SYN cevapsız) MailKit'in
    // varsayılan 120 sn bekleyişi panel isteğini nginx proxy zaman aşımına (~30 sn, HTTP 504) takıyordu.
    //   OperationTimeout: SmtpClient.Timeout — bağlanma dahil her tek okuma/yazma adımı için.
    //   TotalTimeout: bir gönderimin tamamı (bağlan + kimlik doğrula + gönder + kapat); proxy sınırının altında.
    public static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan TotalTimeout = TimeSpan.FromSeconds(20);

    public const string GenericError = "E-posta gönderilemedi. SMTP bağlantısını ve hesap ayarlarını kontrol edin.";
    public const string AuthError = "SMTP kullanıcı adı veya parola kabul edilmedi.";
    // Uygulama şifresi ipucu yalnız Gmail sunucusunda anlamlı; diğer sağlayıcılarda kullanıcıyı yanlış yönlendirir.
    public const string GmailAuthError = AuthError + " Gmail için uygulama şifresi kullanın.";
    public static string AuthErrorFor(string? host) => IsGmailHost(host) ? GmailAuthError : AuthError;
    public const string TlsError = "Güvenli bağlantı kurulamadı; Bağlantı güvenliği ayarını (STARTTLS / SSL/TLS) kontrol edin.";
    public static string ConnectError(string host, int port) =>
        $"SMTP sunucusuna bağlanılamadı ({host}:{port}). Sunucudan bu porta çıkış kapalı olabilir; barındırma sağlayıcınızdan SMTP çıkış izni isteyin.";

    /// <summary>Gönderim hatasının sınıfı (log ve kullanıcı mesajı için).</summary>
    public enum FailureKind { Timeout, Connect, Auth, Tls, Other }

    private readonly IMailConfigurationService _configurationService;
    private readonly ILogger<EmailService> _logger;
    private readonly TimeSpan _totalTimeout;
    private readonly TimeSpan _operationTimeout;

    public EmailService(IMailConfigurationService configurationService, ILogger<EmailService> logger)
        : this(configurationService, logger, TotalTimeout, OperationTimeout)
    {
    }

    // Testler süreleri kısaltabilsin diye; uygulama yukarıdaki sabitleri kullanır.
    public EmailService(IMailConfigurationService configurationService, ILogger<EmailService> logger,
        TimeSpan totalTimeout, TimeSpan operationTimeout)
    {
        _configurationService = configurationService;
        _logger = logger;
        _totalTimeout = totalTimeout;
        _operationTimeout = operationTimeout;
    }

    public async Task<bool> IsEnabledAsync()
    {
        var settings = await _configurationService.GetSettingsAsync();
        return IsUsable(settings);
    }

    public async Task<(bool Success, string? Error)> SendEmailAsync(string toEmail, string toName, string subject, string htmlBody)
    {
        var settings = await _configurationService.GetSettingsAsync();
        if (!IsUsable(settings))
        {
            _logger.LogWarning("E-posta gönderimi devre dışı. SMTP ayarlarını kontrol edin.");
            return (false, "E-posta gönderimi devre dışı.");
        }

        if (string.IsNullOrWhiteSpace(toEmail))
            return (false, "Alıcı e-posta adresi boş.");

        var connected = false;
        try
        {
            var message = new MimeMessage();
            message.From.Add(new MailboxAddress(settings.FromName, settings.FromEmail));
            message.To.Add(new MailboxAddress(toName, toEmail));
            message.Subject = subject;

            var bodyBuilder = new BodyBuilder { HtmlBody = htmlBody };
            message.Body = bodyBuilder.ToMessageBody();

            using var timeout = new CancellationTokenSource(_totalTimeout);
            var ct = timeout.Token;
            using var client = new SmtpClient { Timeout = (int)_operationTimeout.TotalMilliseconds };

            var secureOption = settings.SecurityMode.ToLowerInvariant() switch
            {
                "none" => SecureSocketOptions.None,
                "starttls" => SecureSocketOptions.StartTls,
                "sslonconnect" => SecureSocketOptions.SslOnConnect,
                _ => SecureSocketOptions.Auto
            };

            await client.ConnectAsync(settings.Host, settings.Port, secureOption, ct);
            connected = true;
            await client.AuthenticateAsync(settings.Username, settings.Password, ct);
            await client.SendAsync(message, ct);
            await client.DisconnectAsync(true, ct);

            _logger.LogInformation("E-posta gönderildi.");
            return (true, null);
        }
        catch (Exception ex)
        {
            // SMTP replies/exceptions can echo credentials or guest data. Record only the failure kind and the
            // hotel's own SMTP host; never the password, recipient or message.
            var kind = Classify(ex);
            // OperationalLogFormatter yalnız ErrorType ve Reason alanlarını kayda yazar (diğer özellikler düşer).
            _logger.LogError("E-posta gönderim hatası ({ErrorType}; {Reason}).",
                ex.GetType().Name, $"{kind}, connected={connected}, host={settings.Host}:{settings.Port}");
            return (false, ErrorMessage(kind, connected, settings.Host, settings.Port));
        }
    }

    /// <summary>Hata türü → sınıf. Toplam süre aşımı (iptal) ve MailKit adım zaman aşımı Timeout sayılır.</summary>
    public static FailureKind Classify(Exception ex) => ex switch
    {
        OperationCanceledException or TimeoutException => FailureKind.Timeout,
        SocketException => FailureKind.Connect,
        AuthenticationException => FailureKind.Auth,
        SslHandshakeException => FailureKind.Tls,
        _ => ex.InnerException is { } inner ? Classify(inner) : FailureKind.Other
    };

    /// <summary>
    /// Kullanıcıya gösterilecek mesaj. Zaman aşımı bağlantı kurulmadan olduysa sunucuya ulaşılamıyordur (port kapalı);
    /// bağlandıktan sonraki zaman aşımı genel mesajla bildirilir. host/port otelin kendi girdiği değerlerdir.
    /// </summary>
    public static string ErrorMessage(FailureKind kind, bool connected, string host, int port) => kind switch
    {
        FailureKind.Connect => ConnectError(host, port),
        FailureKind.Timeout when !connected => ConnectError(host, port),
        FailureKind.Auth => AuthErrorFor(host),
        FailureKind.Tls => TlsError,
        _ => GenericError
    };

    /// <summary>smtp.gmail.com / smtp.googlemail.com (ve alt adları). Google Workspace de aynı sunucuyu kullanır.</summary>
    public static bool IsGmailHost(string? host)
    {
        var h = host?.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(h)) return false;
        return h is "gmail.com" or "googlemail.com"
            || h.EndsWith(".gmail.com", StringComparison.Ordinal)
            || h.EndsWith(".googlemail.com", StringComparison.Ordinal);
    }

    private static bool IsUsable(SmtpSettings settings) => settings.IsEnabled
        && !string.IsNullOrWhiteSpace(settings.Host)
        && settings.Port > 0
        && !string.IsNullOrWhiteSpace(settings.Username)
        && !string.IsNullOrWhiteSpace(settings.Password)
        && !string.IsNullOrWhiteSpace(settings.FromEmail);
}
